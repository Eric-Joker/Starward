using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Starward.Features.LiveStreamGrab.Decode;
using Starward.Features.LiveStreamGrab.Flv;
using Starward.Features.LiveStreamGrab.Qr;
using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Starward.Features.LiveStreamGrab.Bilibili;

/// <summary>
/// 一条哔哩哔哩抢码任务的完整流水线。
/// <para>
/// 线程分工（一条任务也是并行的）：
/// <list type="bullet">
/// <item><b>主循环线程</b>：解析房间 → 取播放地址 → 多地址并发竞速连接 → 读 FLV → 解复用 → 把 H.264 样本丢给解码器；断流后重连；</item>
/// <item><b>界面线程</b>：持有 <see cref="MediaPlayer"/>（帧服务器模式），每 100ms 抓一帧并 GPU 缩放到识别尺寸；</item>
/// <item><b>识别线程</b>：拿最新一帧转灰度（按行并行）→ ZXingCpp 识别 → 命中登录二维码就调用登录；</item>
/// <item><b>登录</b>：三步 HTTP（抢码位 / 声称已扫 / 确认授权），成功后整条任务停止。</item>
/// </list>
/// 记分板：帧永远是「最新一帧覆盖旧帧」（容量 1 的通道），积压的帧直接丢，所以延迟不会随时间累积。
/// </para>
/// </summary>
internal sealed class BilibiliGrabSession
{

    /// <summary>连接直播流时同时竞速的地址数。</summary>
    private const int MaxRacingConnections = 3;

    /// <summary>重连退避。</summary>
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1.5);

    /// <summary>等待第一个 FLV 视频块（AVC sequence header）的超时。</summary>
    private static readonly TimeSpan FirstChunkTimeout = TimeSpan.FromSeconds(8);

    /// <summary>状态文本的刷新间隔。</summary>
    private const int StatsIntervalMilliseconds = 700;


    private readonly ILogger _logger;

    private readonly DispatcherQueue _dispatcherQueue;

    private readonly BilibiliLiveClient _client;

    private readonly QrClaimService _claimService;

    private readonly LiveStreamGrabService _service;

    private readonly LiveStreamGrabTask _task;

    private readonly CancellationTokenSource _cancellation = new();

    /// <summary>解码后的画面，容量 1：识别线程永远拿最新一帧。</summary>
    private readonly Channel<LiveVideoFrame> _frames = Channel.CreateBounded<LiveVideoFrame>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
    });

    private readonly QrCodeScanner _scanner = new();

    private H264StreamDecoder? _decoder;

    private byte[]? _avcConfiguration;

    private volatile bool _decoderBroken;

    private volatile bool _succeeded;

    private Task? _scanTask;

    private string? _lastTicket;

    private long _submittedSamples;

    private long _scannedFrames;

    private long _lastScanMilliseconds = -1;

    private long _lastStatsTimestamp;

    private string _streamDescription = "";


    public BilibiliGrabSession(ILogger logger, DispatcherQueue dispatcherQueue, BilibiliLiveClient client, QrClaimService claimService, LiveStreamGrabService service, LiveStreamGrabTask task)
    {
        _logger = logger;
        _dispatcherQueue = dispatcherQueue;
        _client = client;
        _claimService = claimService;
        _service = service;
        _task = task;
    }



    public async Task RunAsync()
    {
        CancellationToken cancellationToken = _cancellation.Token;
        try
        {
            _scanTask = Task.Run(() => ScanLoopAsync(cancellationToken), cancellationToken);
            int transientFailure = 0;
            while (!cancellationToken.IsCancellationRequested && !_succeeded)
            {
                try
                {
                    BilibiliLiveRoom room = await _client.GetRoomAsync(_task.RoomInput, cancellationToken).ConfigureAwait(false);
                    UpdateRoom(room);
                    if (!room.IsLiving)
                    {
                        SetState(LiveStreamGrabTaskState.WaitingForLive);
                        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    SetState(LiveStreamGrabTaskState.Connecting);
                    BilibiliPlayUrlResult playUrl = await _client.GetFlvUrlsAsync(room.RoomId, room.Uid, BilibiliLiveClient.QualityOriginal,
                        BilibiliLiveClient.NormalizeCookie(AppConfig.LiveStreamGrabBilibiliCookie), cancellationToken).ConfigureAwait(false);
                    SetQualityHint(playUrl.QualityHint);
                    if (playUrl.Candidates.Count is 0)
                    {
                        SetDetail("没有拿到可用的直播流地址，稍后重试…");
                        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    using BilibiliLiveStream stream = await ConnectAsync(playUrl.Candidates, cancellationToken).ConfigureAwait(false);
                    SetState(LiveStreamGrabTaskState.Watching);
                    transientFailure = 0;
                    await PumpAsync(stream.Stream, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ArgumentException)
                {
                    // 房间号解析不出来是永久错误，重试没有意义。
                    FailPermanently(Lang.LiveStreamGrabTask_InvalidRoom);
                    break;
                }
                catch (Exception ex)
                {
                    transientFailure++;
                    _logger.LogWarning(ex, "Grab task {id} lost the live stream (failure {failure}).", _task.Id, transientFailure);
                    SetDetail($"直播流中断，正在重连…（{ex.Message}）");
                    await Task.Delay(ReconnectDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await CleanupAsync().ConfigureAwait(false);
        }
    }



    /// <summary>中止任务。</summary>
    public void Stop()
    {
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }



    /// <summary>
    /// 多地址并发竞速：同时连最多三个 CDN 地址，谁先连通用谁，其余立刻释放。
    /// </summary>
    private async Task<BilibiliLiveStream> ConnectAsync(System.Collections.Generic.IReadOnlyList<BilibiliPlayUrlCandidate> candidates, CancellationToken cancellationToken)
    {
        int count = Math.Min(MaxRacingConnections, candidates.Count);
        using CancellationTokenSource raceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new System.Collections.Generic.List<(Task<BilibiliLiveStream> Task, BilibiliPlayUrlCandidate Candidate)>(count);
        for (int i = 0; i < count; i++)
        {
            pending.Add((_client.OpenFlvStreamAsync(candidates[i].Url, raceCancellation.Token), candidates[i]));
        }
        Exception? lastError = null;
        try
        {
            while (pending.Count > 0)
            {
                System.Collections.Generic.List<Task<BilibiliLiveStream>> tasks = new(pending.Count);
                foreach ((Task<BilibiliLiveStream> task, _) in pending)
                {
                    tasks.Add(task);
                }
                Task<BilibiliLiveStream> finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                if (finished.Status is TaskStatus.RanToCompletion)
                {
                    int index = tasks.IndexOf(finished);
                    BilibiliPlayUrlCandidate candidate = pending[index].Candidate;
                    pending.RemoveAt(index);
                    BilibiliLiveStream stream = await finished.ConfigureAwait(false);
                    _streamDescription = candidate.ActualQuality >= BilibiliLiveClient.QualityOriginal ? Lang.LiveStreamGrabTask_OriginalStream : $"qn{candidate.ActualQuality}";
                    // 抢到一条就取消其余连接。
                    raceCancellation.Cancel();
                    return stream;
                }
                int finishedIndex = tasks.IndexOf(finished);
                pending.RemoveAt(finishedIndex);
                try
                {
                    await finished.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
        }
        finally
        {
            // 失败 / 取消时把还在连接的请求一起取消。
            raceCancellation.Cancel();
        }
        throw new IOException("所有直播流地址都连接失败。", lastError);
    }



    /// <summary>
    /// 读 FLV，解复用出 H.264 样本交给解码器。返回意味着流结束，需要重连。
    /// <para>
    /// 刚接到流时 CDN 往往一次灌下来 0.6~3.3 秒的积压数据，直接喂给解码器会让延迟从几秒开始。
    /// 所以先「预热」一小段时间：只保留最近一个 GOP，等积压排空后再从那个关键帧开始解，
    /// 解码器随后会以最快速度把这几帧追上，端到端延迟回到实时。
    /// </para>
    /// </summary>
    private async Task PumpAsync(Stream stream, CancellationToken cancellationToken)
    {
        FlvDemuxer demuxer = new();
        bool decoderReady = false;
        System.Collections.Generic.List<FlvVideoChunk> priming = [];
        long primeStart = Environment.TickCount64;
        bool primed = false;
        using CancellationTokenSource firstChunkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        firstChunkCts.CancelAfter(FirstChunkTimeout);
        await foreach (FlvVideoChunk chunk in demuxer.ReadAsync(stream, firstChunkCts.Token).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunk.IsConfiguration)
            {
                if (!decoderReady)
                {
                    await EnsureDecoderAsync(chunk.Data, cancellationToken).ConfigureAwait(false);
                    decoderReady = true;
                    try
                    {
                        firstChunkCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                continue;
            }
            if (!decoderReady)
            {
                continue;
            }
            if (_decoderBroken)
            {
                throw new IOException("直播解码管线已失效。");
            }
            if (!primed)
            {
                // 接入时 CDN 往往一次灌下来一段积压：只保留最近一个 GOP（从关键帧开始），
                // 等积压排空后整段喂进去让解码器快速追上；中途不能丢帧，否则 B 帧的参考链会断。
                if (chunk.IsKeyFrame)
                {
                    priming.Clear();
                }
                priming.Add(chunk);
                if (Environment.TickCount64 - primeStart > 400 && priming.Count > 0)
                {
                    foreach (FlvVideoChunk pending in priming)
                    {
                        _decoder!.Submit(pending);
                        Interlocked.Increment(ref _submittedSamples);
                    }
                    priming.Clear();
                    primed = true;
                    _logger.LogDebug("Grab task {id} primed the decoder.", _task.Id);
                }
                continue;
            }
            _decoder!.Submit(chunk);
            Interlocked.Increment(ref _submittedSamples);
            UpdateStats();
        }
        throw new IOException("直播流已断开。");
    }



    /// <summary>
    /// 配置解码器。SPS/PPS 变了就重建播放器；没变就复用（重连更快）。
    /// </summary>
    private async Task EnsureDecoderAsync(byte[] configuration, CancellationToken cancellationToken)
    {
        if (!_decoderBroken
            && _decoder is { IsBroken: false } existing
            && _avcConfiguration is { } old
            && old.AsSpan().SequenceEqual(configuration))
        {
            await RunOnUIThreadAsync(() => { existing.ResetStream(); return true; }).WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        H264StreamDecoder? previous = _decoder;
        _decoder = null;
        if (previous is not null)
        {
            await RunOnUIThreadAsync(() =>
            {
                previous.FrameAvailable -= OnFrameAvailable;
                previous.Failed -= OnDecoderFailed;
                previous.Dispose();
                return true;
            }).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        byte[] copy = (byte[])configuration.Clone();
        H264StreamDecoder created = await RunOnUIThreadAsync(() =>
        {
            H264StreamDecoder decoder = new(_logger, _dispatcherQueue);
            decoder.Configure(copy);
            decoder.Start();
            decoder.FrameAvailable += OnFrameAvailable;
            decoder.Failed += OnDecoderFailed;
            return decoder;
        }).WaitAsync(cancellationToken).ConfigureAwait(false);
        _avcConfiguration = copy;
        _decoder = created;
        _decoderBroken = false;
        _logger.LogDebug("Grab task {id} decoder started, {width}x{height}.", _task.Id, created.VideoWidth, created.VideoHeight);
    }



    private void OnFrameAvailable(LiveVideoFrame frame)
    {
        _frames.Writer.TryWrite(frame);
    }



    private void OnDecoderFailed(Exception? error)
    {
        _decoderBroken = true;
        _logger.LogWarning(error, "Grab task {id} decoder failed.", _task.Id);
    }



    /// <summary>
    /// 识别线程：永远处理最新一帧，命中游戏登录二维码立刻抢占。
    /// </summary>
    private async Task ScanLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            LiveVideoFrame frame;
            try
            {
                frame = await _frames.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ChannelClosedException)
            {
                break;
            }
            // 画面太旧说明解码管线卡住了，丢掉这一帧等下一帧，避免拿过期画面扫码。
            if (frame.AgeMilliseconds > 1000)
            {
                continue;
            }
            bool found;
            string? text;
            double milliseconds;
            try
            {
                found = _scanner.TryScan(frame, out text, out milliseconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Scan a live video frame");
                continue;
            }
            Interlocked.Increment(ref _scannedFrames);
            Interlocked.Exchange(ref _lastScanMilliseconds, (long)milliseconds);
            UpdateStats();
            if (!found || string.IsNullOrWhiteSpace(text))
            {
                continue;
            }
            if (!QrLoginLink.TryParse(text, out QrLoginLink link))
            {
                // 直播画面里的其它二维码（商店、社交）直接忽略。
                continue;
            }
            if (link.Ticket == _lastTicket)
            {
                // 同一张码只抢一次。
                continue;
            }
            _lastTicket = link.Ticket;
            SetState(LiveStreamGrabTaskState.Claiming);
            SetDetail(Lang.LiveStreamGrabTask_Claiming);
            try
            {
                QrClaimResult result = await _claimService.ClaimAsync(link, cancellationToken).ConfigureAwait(false);
                if (result.Success)
                {
                    _succeeded = true;
                    _service.Post(() =>
                    {
                        _task.State = LiveStreamGrabTaskState.Claimed;
                        _task.Result = string.Format(Lang.LiveStreamGrabTask_ClaimedWithAccount, result.AccountDisplayName ?? "", result.AppName ?? "");
                        _task.Detail = "";
                    });
                    Stop();
                    break;
                }
                if (result.AlreadyClaimed)
                {
                    SetDetail(Lang.LiveStreamGrabTask_QrTakenByOthers);
                    continue;
                }
                if (result.Retcode is -100 or -111 or 10001 or -10001)
                {
                    // 账号本身的凭据问题，换下一张码也没用。
                    FailPermanently(result.Message);
                    break;
                }
                SetDetail(result.Message);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Grab task {id} claim the QR code", _task.Id);
                SetDetail(ex.Message);
            }
        }
    }



    private async Task CleanupAsync()
    {
        try
        {
            _frames.Writer.TryComplete();
        }
        catch
        {
        }
        if (_scanTask is not null)
        {
            try
            {
                await _scanTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }
        H264StreamDecoder? decoder = _decoder;
        _decoder = null;
        if (decoder is not null)
        {
            try
            {
                await RunOnUIThreadAsync(() =>
                {
                    decoder.FrameAvailable -= OnFrameAvailable;
                    decoder.Failed -= OnDecoderFailed;
                    decoder.Dispose();
                    return true;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Dispose the grab task decoder");
            }
        }
        _service.Post(() =>
        {
            if (_task.State is not (LiveStreamGrabTaskState.Claimed or LiveStreamGrabTaskState.Failed))
            {
                _task.State = LiveStreamGrabTaskState.Aborted;
                _task.Detail = Lang.LiveStreamGrabTask_Aborted;
            }
        });
        _cancellation.Dispose();
    }



    private void UpdateRoom(BilibiliLiveRoom room)
    {
        _service.Post(() =>
        {
            if (_task.RoomId != room.RoomId)
            {
                _task.RoomId = room.RoomId;
            }
            if (_task.RoomTitle != room.Title)
            {
                _task.RoomTitle = room.Title;
            }
        });
    }



    private void SetState(LiveStreamGrabTaskState state)
    {
        _service.Post(() => _task.State = state);
    }



    /// <summary>把“为什么没拿到原画”的说明写到任务行上；拿不到原因时清空。</summary>
    private void SetQualityHint(string? hint)
    {
        string text = hint ?? "";
        _service.Post(() => _task.Warning = text);
    }



    private void SetDetail(string detail)
    {
        _service.Post(() => _task.Detail = detail);
    }



    private void FailPermanently(string message)
    {
        _succeeded = true;
        _service.Post(() =>
        {
            _task.State = LiveStreamGrabTaskState.Failed;
            _task.Result = message;
        });
        Stop();
    }



    /// <summary>
    /// 大约每 0.7 秒刷新一次任务行第二行：分辨率、解码帧数、识别次数、单帧识别耗时。
    /// </summary>
    private void UpdateStats()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastStatsTimestamp) < StatsIntervalMilliseconds)
        {
            return;
        }
        if (Interlocked.Exchange(ref _lastStatsTimestamp, now) == now)
        {
            return;
        }
        if (_succeeded)
        {
            return;
        }
        long samples = Interlocked.Read(ref _submittedSamples);
        long scanned = Interlocked.Read(ref _scannedFrames);
        long milliseconds = Interlocked.Read(ref _lastScanMilliseconds);
        H264StreamDecoder? decoder = _decoder;
        string resolution = decoder is null ? "" : $"{decoder.VideoWidth}x{decoder.VideoHeight}";
        string detail = string.Format(Lang.LiveStreamGrabTask_Stats, resolution, _streamDescription, samples, scanned, milliseconds >= 0 ? milliseconds : 0);
        _service.Post(() =>
        {
            if (_task.State is LiveStreamGrabTaskState.Watching or LiveStreamGrabTaskState.Connecting)
            {
                _task.Detail = detail;
            }
        });
    }



    private Task<T> RunOnUIThreadAsync<T>(Func<T> function)
    {
        if (_dispatcherQueue.HasThreadAccess)
        {
            try
            {
                return Task.FromResult(function());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }
        TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                completion.SetResult(function());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }))
        {
            completion.SetException(new InvalidOperationException("The UI thread is gone."));
        }
        return completion.Task;
    }


}
