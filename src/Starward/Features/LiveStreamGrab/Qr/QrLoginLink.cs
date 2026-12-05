using System;
using System.Collections.Generic;

namespace Starward.Features.LiveStreamGrab.Qr;

/// <summary>
/// 游戏内扫码登录的二维码内容，例如：
/// <code>https://user.mihoyo.com/qr_code_in_game.html?app_id=8&amp;app_name=崩坏:星穹铁道&amp;bbs=true&amp;biz_key=hkrpg_cn&amp;expire=1796871063&amp;ticket=6b137c17b08e100f2e307db6</code>
/// <para>
/// 直播画面里可能同时出现别的二维码（商店、社交、支付），只认这种结构、且 ticket 非空、尚未过期的。
/// </para>
/// </summary>
internal sealed class QrLoginLink
{

    /// <summary>二维码里的原始内容。</summary>
    public string Text { get; private init; } = "";

    /// <summary>扫码登录票据。</summary>
    public string Ticket { get; private init; } = "";

    /// <summary>应用标识，例如星铁国服是 8。</summary>
    public string AppId { get; private init; } = "";

    /// <summary>游戏标识，例如 <c>hkrpg_cn</c>。</summary>
    public string BizKey { get; private init; } = "";

    public string AppName { get; private init; } = "";

    /// <summary>过期时间（Unix 秒）。</summary>
    public long Expire { get; private init; }


    public DateTimeOffset ExpireTime => DateTimeOffset.FromUnixTimeSeconds(Expire);


    public bool IsExpired => Expire > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= Expire;


    public bool IsGenshin => BizKey.StartsWith("hk4e", StringComparison.OrdinalIgnoreCase);

    public bool IsStarRail => BizKey.StartsWith("hkrpg", StringComparison.OrdinalIgnoreCase);

    public bool IsZZZ => BizKey.StartsWith("nap", StringComparison.OrdinalIgnoreCase);



    /// <summary>
    /// 解析二维码文本。不符合游戏内扫码登录格式的直接返回 false（调用方应忽略）。
    /// </summary>
    public static bool TryParse(string? text, out QrLoginLink link)
    {
        link = null!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2048)
        {
            return false;
        }
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        if (uri.Scheme is not "https")
        {
            return false;
        }
        // 国服 user.mihoyo.com，国际服 user.hoyoverse.com。
        if (!(uri.Host.Equals("user.mihoyo.com", StringComparison.OrdinalIgnoreCase)
              || uri.Host.Equals("user.hoyoverse.com", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        if (!uri.AbsolutePath.Equals("/qr_code_in_game.html", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        Dictionary<string, string> query = ParseQuery(uri.Query);
        if (!query.TryGetValue("ticket", out string? ticket) || string.IsNullOrWhiteSpace(ticket))
        {
            return false;
        }
        if (!query.TryGetValue("app_id", out string? appId) || string.IsNullOrWhiteSpace(appId))
        {
            return false;
        }
        query.TryGetValue("biz_key", out string? bizKey);
        query.TryGetValue("app_name", out string? appName);
        long expire = 0;
        if (query.TryGetValue("expire", out string? expireText))
        {
            _ = long.TryParse(expireText, out expire);
        }
        link = new QrLoginLink
        {
            Text = text.Trim(),
            Ticket = ticket,
            AppId = appId,
            BizKey = bizKey ?? "",
            AppName = appName ?? "",
            Expire = expire,
        };
        return !link.IsExpired;
    }



    private static Dictionary<string, string> ParseQuery(string query)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (query.Length <= 1)
        {
            return result;
        }
        foreach (string pair in query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = pair.IndexOf('=');
            if (index <= 0)
            {
                continue;
            }
            string key = Uri.UnescapeDataString(pair[..index]);
            string value = Uri.UnescapeDataString(pair[(index + 1)..]);
            result[key] = value;
        }
        return result;
    }


    public override string ToString() => Text;

}
