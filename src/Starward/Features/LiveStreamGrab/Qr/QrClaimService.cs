using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.DeviceFp;
using Starward.Core.Passport;
using Starward.Features.Account;
using Starward.Features.GameRecord;
using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.LiveStreamGrab.Qr;

/// <summary>
/// 抢码结果。
/// </summary>
internal sealed class QrClaimResult
{

    public bool Success { get; init; }

    /// <summary>失败时给界面看的说明。</summary>
    public string Message { get; init; } = "";

    /// <summary>失败时的服务端返回码，0 表示本地失败。</summary>
    public int Retcode { get; init; }

    /// <summary>被登录的游戏名（第一步返回）。</summary>
    public string? AppName { get; init; }

    /// <summary>确认方账号的脱敏名（第二步返回），即“用哪个账号登录”。</summary>
    public string? AccountDisplayName { get; init; }

    /// <summary>二维码已被别人先扫掉。</summary>
    public bool AlreadyClaimed { get; init; }


    public static QrClaimResult Fail(string message, int retcode = 0) => new()
    {
        Message = message,
        Retcode = retcode,
    };

}



/// <summary>
/// 抢码的登录部分：拿到二维码后立刻用「账号中心当前选中的通行证」完成授权。
/// <para>
/// 流程（来自米游社 App 抓包）：
/// <list type="number">
/// <item>游戏 SDK 的 <c>combo/panda/qrcode/scan</c>：消费二维码 ticket，换到通行证的 <c>tk</c>。
/// 这一步不需要登录态、先到先得，被别人抢先会返回 -107；</item>
/// <item>通行证的 <c>scanQRLogin</c>：用当前账号的 SToken 声称已扫码；</item>
/// <item>通行证的 <c>confirmQRLogin</c>：确认授权。之后直播画面里那台游戏客户端会用当前账号登录。</item>
/// </list>
/// 工具只做前三步，不等游戏端登录结果（那一步只有游戏客户端自己能查）。
/// </para>
/// </summary>
internal sealed class QrClaimService
{

    private readonly ILogger<QrClaimService> _logger;

    private readonly PassportClient _passportClient;

    private readonly PassportAccountService _accountService;

    private readonly GameRecordRoleService _gameRecordRoleService;


    public QrClaimService(ILogger<QrClaimService> logger, PassportClient passportClient, PassportAccountService accountService, GameRecordRoleService gameRecordRoleService)
    {
        _logger = logger;
        _passportClient = passportClient;
        _accountService = accountService;
        _gameRecordRoleService = gameRecordRoleService;
    }



    /// <summary>
    /// 当前账号中心选中的通行证能否用来抢码；不能用时返回原因。
    /// </summary>
    public string? GetCurrentAccountUnavailableReason()
    {
        try
        {
            if (!_accountService.IsLoggedIn || _accountService.TokenSet is not { } tokenSet)
            {
                return "账号中心没有登录通行证账号。";
            }
            if (tokenSet.Region is not ServerRegion.miHoYo)
            {
                return "抢码只支持国服通行证账号。";
            }
            if (!tokenSet.HasStoken)
            {
                return "当前通行证的登录凭据不完整，请重新登录。";
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Check the current passport account");
            return "读取当前通行证账号失败。";
        }
    }



    /// <summary>
    /// 用当前通行证账号抢占这一张二维码。
    /// </summary>
    public async Task<QrClaimResult> ClaimAsync(QrLoginLink link, CancellationToken cancellation = default)
    {
        if (GetCurrentAccountUnavailableReason() is { } reason)
        {
            return QrClaimResult.Fail(reason);
        }
        PassportTokenSet tokenSet = _accountService.TokenSet!;
        string stoken = tokenSet.Stoken!;
        string mid = tokenSet.Mid!;
        if (!int.TryParse(link.AppId, NumberStyles.None, CultureInfo.InvariantCulture, out int appId))
        {
            return QrClaimResult.Fail($"二维码里的 app_id（{link.AppId}）无法识别。");
        }
        string? sdkHost = GetSdkHost(link.BizKey);
        if (sdkHost is null)
        {
            return QrClaimResult.Fail($"暂不支持这个游戏的二维码（biz_key = {link.BizKey}）。");
        }
        AndroidDeviceInfo? device = await GetDeviceInfoAsync(cancellation).ConfigureAwait(false);

        // 第一步：抢下二维码（先到先得，一旦被别人抢先就整张码作废）。
        PassportResult scanResult = await _passportClient.PandaQrScanAsync(sdkHost, link.BizKey, appId, link.Ticket, device, cancellation).ConfigureAwait(false);
        if (scanResult.Retcode is not 0)
        {
            return HandlePandaScanFailure(scanResult);
        }
        if (!TryReadPassportQrUrl(scanResult.Data, out string passportTicket, out string tokenTypes))
        {
            return QrClaimResult.Fail("二维码票据的返回内容无法解析。", scanResult.Retcode);
        }

        // 第二步：声称已扫码（用当前账号的 SToken 授权）。
        PassportResult scanQrResult = await _passportClient.ScanQrLoginAsync(passportTicket, tokenTypes, stoken, mid, device, cancellation).ConfigureAwait(false);
        if (scanQrResult.Retcode is not 0)
        {
            return HandlePassportFailure("scanQRLogin", scanQrResult);
        }
        string? appName = TryReadString(scanQrResult.Data, "app_name");
        string? accountDisplayName = TryReadString(scanQrResult.Data, "account_disp_name");

        // 第三步：确认授权。
        PassportResult confirmResult = await _passportClient.ConfirmQrLoginAsync(passportTicket, tokenTypes, stoken, mid, device, cancellation).ConfigureAwait(false);
        if (confirmResult.Retcode is not 0)
        {
            return HandlePassportFailure("confirmQRLogin", confirmResult);
        }
        _logger.LogInformation("Claimed the live stream QR code, game {app}, account {account}.", appName, accountDisplayName);
        return new QrClaimResult
        {
            Success = true,
            AppName = appName,
            AccountDisplayName = accountDisplayName,
        };
    }



    private QrClaimResult HandlePandaScanFailure(PassportResult result)
    {
        // -107：这张码已经别人先扫掉了，不是错误，等画面里出现下一张即可。
        if (result.Retcode is -107)
        {
            return new QrClaimResult
            {
                Message = "二维码已被别人抢先扫掉",
                Retcode = result.Retcode,
                AlreadyClaimed = true,
            };
        }
        if (result.Retcode is -105)
        {
            return QrClaimResult.Fail("二维码所属的服务器与请求域名不一致（-105）。", result.Retcode);
        }
        if (result.Retcode is -3503)
        {
            return QrClaimResult.Fail("请求被米哈游风控拦截（-3503），请稍后再试。", result.Retcode);
        }
        return QrClaimResult.Fail($"抢占二维码失败：{result.Retcode} {result.Message}", result.Retcode);
    }



    private QrClaimResult HandlePassportFailure(string action, PassportResult result)
    {
        if (result.Retcode is -100 or -111 or 10001 or -10001)
        {
            return QrClaimResult.Fail("当前通行证的登录凭据不能用于扫码确认（-100）。请在账号中心右键「+」按钮，通过 Cookie 导入登录该账号后再试。", result.Retcode);
        }
        return QrClaimResult.Fail($"{action} 失败：{result.Retcode} {result.Message}", result.Retcode);
    }



    /// <summary>
    /// 从 <c>passport_qr_url</c> 里取出 <c>tk</c> 和 <c>token_types</c>；后面两步都用这两个值。
    /// </summary>
    private static bool TryReadPassportQrUrl(JsonElement? data, out string passportTicket, out string tokenTypes)
    {
        passportTicket = "";
        tokenTypes = "1";
        if (data is not { ValueKind: JsonValueKind.Object } value
            || !value.TryGetProperty("passport_qr_url", out JsonElement urlElement)
            || urlElement.ValueKind is not JsonValueKind.String)
        {
            return false;
        }
        string? url = urlElement.GetString();
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = pair.IndexOf('=');
            if (index <= 0)
            {
                continue;
            }
            string key = pair[..index];
            string pairValue = Uri.UnescapeDataString(pair[(index + 1)..]);
            if (key is "tk")
            {
                passportTicket = pairValue;
            }
            else if (key is "token_types")
            {
                tokenTypes = pairValue;
            }
        }
        return passportTicket.Length > 0;
    }



    private static string? TryReadString(JsonElement? data, string name)
    {
        if (data is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out JsonElement element) && element.ValueKind is JsonValueKind.String)
        {
            return element.GetString();
        }
        return null;
    }



    /// <summary>
    /// 从 <c>biz_key</c> 推断游戏 SDK 域名。国内各游戏是 <c>{前缀}-sdk.mihoyo.com</c>。
    /// </summary>
    private static string? GetSdkHost(string bizKey)
    {
        if (string.IsNullOrWhiteSpace(bizKey))
        {
            return null;
        }
        if (bizKey.EndsWith("_global", StringComparison.OrdinalIgnoreCase))
        {
            string prefix = bizKey[..bizKey.IndexOf('_')];
            return $"https://{prefix}-sdk-os.hoyoverse.com";
        }
        int index = bizKey.IndexOf('_');
        string name = index > 0 ? bizKey[..index] : bizKey;
        return name switch
        {
            "hk4e" or "hkrpg" or "nap" or "bh3" => $"https://{name}-sdk.mihoyo.com",
            _ => null,
        };
    }



    private async Task<AndroidDeviceInfo?> GetDeviceInfoAsync(CancellationToken cancellation)
    {
        try
        {
            return await _gameRecordRoleService.GetDeviceInfoAsync(ServerRegion.miHoYo, cancellation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Get the android device info for the QR claim");
            return null;
        }
    }


}
