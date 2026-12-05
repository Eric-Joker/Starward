using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.LiveStreamGrab.Bilibili;

/// <summary>
/// B 站直播间的只读接口，只做抢码需要的两件事：
/// <list type="number">
/// <item>把用户填的直播间地址 / 房间号（可能是短号）解析成真实房间号，并确认是否在直播；</item>
/// <item>拿到「http-flv + avc + 原画」的播放地址候选，并把被二压的流排到后面。</item>
/// </list>
/// 全部接口匿名可用（实测不要求 cookie），带上浏览器 UA / Referer / Origin 即可。
/// </summary>
internal sealed partial class BilibiliLiveClient
{

    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string LiveReferer = "https://live.bilibili.com/";

    /// <summary>B 站接口里「原画」的画质编号。</summary>
    public const int QualityOriginal = 10000;


    private readonly ILogger<BilibiliLiveClient> _logger;

    /// <summary>调 API 用的客户端：有超时、允许解压。</summary>
    private readonly HttpClient _apiClient;

    /// <summary>拉直播流用的客户端：无限长响应、不解压、HTTP/1.1。</summary>
    private readonly HttpClient _streamClient;


    public BilibiliLiveClient(ILogger<BilibiliLiveClient> logger)
    {
        _logger = logger;
        _apiClient = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        _streamClient = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            UseCookies = false,
        })
        {
            // 直播流是无限长的响应体，不能有整体超时。
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
    }



    /// <summary>
    /// 把用户输入（直播间地址 / 短号 / 房间号）解析成真实房间号。
    /// </summary>
    /// <param name="input">例如 <c>https://live.bilibili.com/6</c>、<c>6</c>、<c>房间号:7734200</c>。</param>
    public async Task<BilibiliLiveRoom> GetRoomAsync(string input, CancellationToken cancellation = default)
    {
        if (!TryParseRoomNumber(input, out long roomNumber))
        {
            throw new ArgumentException($"Can not parse a room number from \"{input}\".", nameof(input));
        }
        string url = $"https://api.live.bilibili.com/room/v1/Room/get_info?room_id={roomNumber}";
        using HttpResponseMessage response = await SendApiAsync(url, null, cancellation).ConfigureAwait(false);
        using JsonDocument document = await ReadJsonAsync(response, cancellation).ConfigureAwait(false);
        JsonElement root = document.RootElement;
        int code = root.TryGetProperty("code", out JsonElement codeElement) ? codeElement.GetInt32() : -1;
        if (code != 0 || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind is not JsonValueKind.Object)
        {
            string message = root.TryGetProperty("message", out JsonElement messageElement) ? messageElement.GetString() ?? "" : "";
            throw new InvalidOperationException($"Bilibili room API failed: {code} {message}");
        }
        return new BilibiliLiveRoom
        {
            RoomId = data.TryGetProperty("room_id", out JsonElement roomId) ? roomId.GetInt64() : roomNumber,
            ShortId = data.TryGetProperty("short_id", out JsonElement shortId) ? shortId.GetInt64() : 0,
            Uid = data.TryGetProperty("uid", out JsonElement uid) ? uid.GetInt64() : 0,
            LiveStatus = data.TryGetProperty("live_status", out JsonElement liveStatus) ? liveStatus.GetInt32() : 0,
            Title = data.TryGetProperty("title", out JsonElement title) ? title.GetString() ?? "" : "",
        };
    }



    /// <summary>
    /// 拿到直播间当前的播放地址候选，按「是否真原画」排好序。
    /// <para>
    /// B 站现在会把大多数「原画」二压（延迟多 2~3 秒），判定依据是 base_url 的后缀：
    /// <c>_bluray</c> / <c>_2500</c> / <c>_minihevc</c> / <c>_prohdr</c> 之类都是转码流；
    /// 真原画的 base_url 形如 <c>live_&lt;base36(uid)&gt;_xxx.flv</c> 且 extra 里带 <c>suffix=origin</c>。
    /// </para>
    /// </summary>
    /// <param name="roomId">真实房间号。</param>
    /// <param name="anchorUid">主播 UID，用来识别真原画的文件名。</param>
    /// <param name="quality">请求的画质；服务端可能降级，以候选里的 <see cref="BilibiliPlayUrlCandidate.ActualQuality"/> 为准。</param>
    public async Task<BilibiliPlayUrlResult> GetFlvUrlsAsync(long roomId, long anchorUid, int quality = QualityOriginal, string? cookie = null, CancellationToken cancellation = default)
    {
        string url = $"https://api.live.bilibili.com/xlive/web-room/v2/index/getRoomPlayInfo" +
                     $"?room_id={roomId}&no_playurl=0&mask=1&protocol=0&format=0&codec=0,1&qn={quality}" +
                     $"&platform=web&dolby=5&panorama=1&hdr_type=0&web_location=444.8";
        using HttpResponseMessage response = await SendApiAsync(url, cookie, cancellation).ConfigureAwait(false);
        using JsonDocument document = await ReadJsonAsync(response, cancellation).ConfigureAwait(false);
        JsonElement root = document.RootElement;
        int code = root.TryGetProperty("code", out JsonElement codeElement) ? codeElement.GetInt32() : -1;
        if (code != 0 || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind is not JsonValueKind.Object)
        {
            string message = root.TryGetProperty("message", out JsonElement messageElement) ? messageElement.GetString() ?? "" : "";
            throw new InvalidOperationException($"Bilibili playurl API failed: {code} {message}");
        }
        List<BilibiliPlayUrlCandidate> candidates = [];
        int hevcQuality = 0;
        if (data.TryGetProperty("playurl_info", out JsonElement playurlInfo)
            && playurlInfo.ValueKind is JsonValueKind.Object
            && playurlInfo.TryGetProperty("playurl", out JsonElement playurl)
            && playurl.TryGetProperty("stream", out JsonElement streams)
            && streams.ValueKind is JsonValueKind.Array)
        {
            int order = 0;
            foreach (JsonElement stream in streams.EnumerateArray())
            {
                if (!string.Equals(stream.TryGetProperty("protocol_name", out JsonElement protocol) ? protocol.GetString() : null, "http_stream", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!stream.TryGetProperty("format", out JsonElement formats) || formats.ValueKind is not JsonValueKind.Array)
                {
                    continue;
                }
                foreach (JsonElement format in formats.EnumerateArray())
                {
                    if (!string.Equals(format.TryGetProperty("format_name", out JsonElement formatName) ? formatName.GetString() : null, "flv", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!format.TryGetProperty("codec", out JsonElement codecs) || codecs.ValueKind is not JsonValueKind.Array)
                    {
                        continue;
                    }
                    foreach (JsonElement codec in codecs.EnumerateArray())
                    {
                        string codecName = codec.TryGetProperty("codec_name", out JsonElement codecNameElement) ? codecNameElement.GetString() ?? "" : "";
                        int actualQuality = codec.TryGetProperty("current_qn", out JsonElement currentQn) ? currentQn.GetInt32() : 0;
                        if (!string.Equals(codecName, "avc", StringComparison.Ordinal))
                        {
                            // HEVC 这边只看画质，用来解释“为什么没拿到原画”；FLV 里的 HEVC 封装和解码管线都不一样，先不接。
                            if (string.Equals(codecName, "hevc", StringComparison.Ordinal))
                            {
                                hevcQuality = Math.Max(hevcQuality, actualQuality);
                            }
                            continue;
                        }
                        string baseUrl = codec.TryGetProperty("base_url", out JsonElement baseUrlElement) ? baseUrlElement.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(baseUrl))
                        {
                            continue;
                        }
                        if (!codec.TryGetProperty("url_info", out JsonElement urlInfos) || urlInfos.ValueKind is not JsonValueKind.Array)
                        {
                            continue;
                        }
                        foreach (JsonElement urlInfo in urlInfos.EnumerateArray())
                        {
                            string host = urlInfo.TryGetProperty("host", out JsonElement hostElement) ? hostElement.GetString() ?? "" : "";
                            string extra = urlInfo.TryGetProperty("extra", out JsonElement extraElement) ? extraElement.GetString() ?? "" : "";
                            if (string.IsNullOrWhiteSpace(host))
                            {
                                continue;
                            }
                            // PCDN 节点丢包和限速严重，直接排除。
                            if (host.Contains(".mcdn.", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            candidates.Add(new BilibiliPlayUrlCandidate
                            {
                                Url = host + baseUrl + extra,
                                Host = host,
                                ActualQuality = actualQuality,
                                IsOriginal = IsOriginalStream(anchorUid, baseUrl, extra),
                                Order = order++,
                            });
                        }
                    }
                }
            }
        }
        // 真原画优先，其次按接口给的 CDN 主备顺序。
        candidates.Sort((x, y) =>
        {
            int quality = y.IsOriginal.CompareTo(x.IsOriginal);
            return quality != 0 ? quality : x.Order.CompareTo(y.Order);
        });
        int bestQuality = candidates.Count > 0 ? candidates[0].ActualQuality : 0;
        bool bestIsOriginal = candidates.Count > 0 && candidates[0].IsOriginal;
        string? qualityHint = BuildQualityHint(bestQuality, hevcQuality, string.IsNullOrWhiteSpace(cookie));
        _logger.LogDebug("Got {count} flv play url candidate(s) for room {roomId}, quality {quality}, original {original}, hevc quality {hevc}.",
            candidates.Count, roomId, bestQuality, bestIsOriginal, hevcQuality);
        return new BilibiliPlayUrlResult
        {
            Candidates = candidates,
            QualityHint = qualityHint,
        };
    }



    /// <summary>
    /// 拿不到原画时给界面的说明。
    /// <para>
    /// <c>qn = 10000</c> 在 B 站的定义里就是原画档位，所以 qn ≥ 10000 直接当作原画，不给任何提示；
    /// 只有 qn 低于 10000 才可能是未登录 / 清晰度限制 / 原画只有 HEVC。
    /// </para>
    /// </summary>
    /// <param name="bestQuality">候选里最高的 qn（即服务端实际给的画质）。</param>
    /// <param name="hevcQuality">HEVC 一侧能拿到的最高 qn，用来解释“原画只有 HEVC”。</param>
    /// <param name="anonymous">请求时有没有带 B 站 Cookie。</param>
    internal static string? BuildQualityHint(int bestQuality, int hevcQuality, bool anonymous)
    {
        if (bestQuality >= QualityOriginal)
        {
            return null;
        }
        if (hevcQuality > bestQuality)
        {
            return $"该直播间的原画只有 HEVC 编码（qn {hevcQuality}），当前版本只支持 H.264，所以拿到的是 qn {bestQuality} 的转码流。";
        }
        if (anonymous)
        {
            return $"B 站未登录时最高只给 720P，所以拿到的是 qn {bestQuality}；在「B 站 Cookie」里填上浏览器 Cookie 才能拉到原画。";
        }
        return $"当前账号在这个直播间最高只能拿到 qn {bestQuality}（原画可能只对更高等级/粉丝开放）。";
    }




    /// <summary>
    /// 打开 http-flv 直播流。调用方负责释放返回的 <see cref="BilibiliLiveStream"/>。
    /// </summary>
    public async Task<BilibiliLiveStream> OpenFlvStreamAsync(string url, CancellationToken cancellation = default)
    {
        HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Referer", LiveReferer);
        request.Headers.TryAddWithoutValidation("Origin", "https://live.bilibili.com");
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        HttpResponseMessage response = await _streamClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Open live stream failed: {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);
            }
            System.IO.Stream stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            return new BilibiliLiveStream(response, stream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }



    /// <summary>
    /// 判断一个 base_url 是不是主播推的真原画（没有经过二压转码）。
    /// </summary>
    public static bool IsOriginalStream(long anchorUid, string baseUrl, string extra)
    {
        // 转码档位都写在文件名里，看到这些后缀就一定不是原画。
        if (baseUrl.Contains("_bluray", StringComparison.OrdinalIgnoreCase)
            || baseUrl.Contains("_minihevc", StringComparison.OrdinalIgnoreCase)
            || baseUrl.Contains("_hevc", StringComparison.OrdinalIgnoreCase)
            || baseUrl.Contains("_prohdr", StringComparison.OrdinalIgnoreCase)
            || baseUrl.Contains("_2500", StringComparison.Ordinal)
            || baseUrl.Contains("_1500", StringComparison.Ordinal)
            || baseUrl.Contains("_4000", StringComparison.Ordinal)
            || baseUrl.Contains("_8000", StringComparison.Ordinal))
        {
            return false;
        }
        // 真原画：文件名里的 uid 段是 base36（新格式）或十进制（老格式）。
        if (anchorUid > 0)
        {
            if (baseUrl.Contains($"/live_{anchorUid}_", StringComparison.Ordinal))
            {
                return true;
            }
            string base36 = Base36Encode(anchorUid);
            if (baseUrl.Contains($"/live_{base36}_", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return extra.Contains("suffix=origin", StringComparison.OrdinalIgnoreCase)
            || extra.Contains("info_source=origin", StringComparison.OrdinalIgnoreCase);
    }



    private static string Base36Encode(long value)
    {
        const string chars = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value <= 0)
        {
            return "0";
        }
        Span<char> buffer = stackalloc char[16];
        int index = buffer.Length;
        while (value > 0)
        {
            buffer[--index] = chars[(int)(value % 36)];
            value /= 36;
        }
        return new string(buffer[index..]);
    }



    /// <summary>
    /// 规范化用户填的 B 站 Cookie：允许只贴 SESSDATA 的值，自动补上键名。
    /// </summary>
    public static string? NormalizeCookie(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }
        string cookie = input.Trim();
        if (cookie.Contains('='))
        {
            return cookie;
        }
        return "SESSDATA=" + cookie;
    }



    /// <summary>
    /// 从用户输入里抠出房间号。支持直播间地址、短号、纯数字，以及“房间号:xxxx”这种带前缀的写法。
    /// </summary>
    public static bool TryParseRoomNumber(string? input, out long roomNumber)
    {
        roomNumber = 0;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }
        Match match = RoomNumberRegex().Match(input);
        return match.Success && long.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out roomNumber) && roomNumber > 0;
    }



    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex RoomNumberRegex();



    private async Task<HttpResponseMessage> SendApiAsync(string url, string? cookie, CancellationToken cancellation)
    {
        HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Referer", LiveReferer);
        request.Headers.TryAddWithoutValidation("Origin", "https://live.bilibili.com");
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            // 登录态只发给 B 站接口，拉视频流（CDN）时不带，避免 Cookie 外泄。
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
        HttpResponseMessage response = await _apiClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new HttpRequestException($"Bilibili API failed: {url}", null, response.StatusCode);
        }
        return response;
    }



    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        using System.IO.Stream stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, default, cancellation).ConfigureAwait(false);
    }


}



/// <summary>播放地址查询结果：可用的 http-flv/avc 候选，以及拿不到原画时的原因说明。</summary>
internal sealed class BilibiliPlayUrlResult
{

    public IReadOnlyList<BilibiliPlayUrlCandidate> Candidates { get; init; } = [];

    /// <summary>拿不到原画时给界面看的说明（未登录 / 只有 HEVC / 受清晰度限制）。</summary>
    public string? QualityHint { get; init; }

}



/// <summary>直播间基本信息。</summary>
internal sealed class BilibiliLiveRoom
{

    public long RoomId { get; init; }

    public long ShortId { get; init; }

    public long Uid { get; init; }

    /// <summary>0 未开播、1 直播中、2 轮播。</summary>
    public int LiveStatus { get; init; }

    public string Title { get; init; } = "";


    public bool IsLiving => LiveStatus is 1;

}



/// <summary>一个 http-flv 播放地址候选。</summary>
internal sealed class BilibiliPlayUrlCandidate
{

    public string Url { get; init; } = "";

    public string Host { get; init; } = "";

    /// <summary>服务端实际给出的画质编号（10000 为原画）。</summary>
    public int ActualQuality { get; init; }

    /// <summary>是不是主播推的真原画（没有二压转码）。</summary>
    public bool IsOriginal { get; init; }

    /// <summary>接口返回顺序，越小越是主线路。</summary>
    public int Order { get; init; }

}



/// <summary>一条已建立的 http-flv 直播流，释放时同时释放底层响应。</summary>
internal sealed class BilibiliLiveStream : IDisposable
{

    private readonly HttpResponseMessage _response;

    public System.IO.Stream Stream { get; }

    public BilibiliLiveStream(HttpResponseMessage response, System.IO.Stream stream)
    {
        _response = response;
        Stream = stream;
    }


    public void Dispose()
    {
        Stream.Dispose();
        _response.Dispose();
    }

}
