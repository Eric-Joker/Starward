using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Starward.Features.LiveStreamGrab.Flv;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Security.Cryptography;

namespace Starward.Features.LiveStreamGrab.Decode;

/// <summary>
/// 一帧解码好的画面（BGRA 像素，只在内存里，用完即弃）。
/// </summary>
internal sealed class LiveVideoFrame
{

    public LiveVideoFrame(byte[] pixels, int width, int height, long sequence, long captureTimestamp)
    {
        Pixels = pixels;
        Width = width;
        Height = height;
        Sequence = sequence;
        CaptureTimestamp = captureTimestamp;
    }


    /// <summary>BGRA8 像素。</summary>
    public byte[] Pixels { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>帧序号，单调递增。</summary>
    public long Sequence { get; }

    /// <summary>取帧时刻的 <see cref="Stopwatch"/> 时间戳，用来量端到端延迟。</summary>
    public long CaptureTimestamp { get; }


    /// <summary>离现在过了多少毫秒。</summary>
    public double AgeMilliseconds => (Stopwatch.GetTimestamp() - CaptureTimestamp) * 1000.0 / Stopwatch.Frequency;

}



/// <summary>
/// 把 FLV 解出来的 H.264 访问单元喂给系统解码器，并只暴露「最新一帧」。
/// <para>
/// 实现方式：<see cref="MediaStreamSource"/> 是拉模型（<see cref="MediaStreamSource.SampleRequested"/>），
/// 我们把解复用得到的样本放进队列，事件里用 deferral 等新样本；这样既不用自己插桩 MF 管线，
/// 又能保证解码器永远只拿到刚到达的样本，不会在应用层堆缓冲。
/// </para>
/// <para>
/// 时间轴：解码时间按流内 DTS 单调推进，呈现时间用流内 PTS（DTS + CTS）。
/// B 站 1080P 高帧率流带 B 帧（CTS 可达几百毫秒），必须按真实 PTS/DTS 喂，否则渲染器几乎不出帧；
/// 只在关键帧上跳帧，跳完把时间轴重新对齐到当前时刻。
/// </para>
/// <para>
/// 播放器开帧服务器模式（<see cref="MediaPlayer.IsVideoFrameServerEnabled"/>），
/// <see cref="MediaPlayer.VideoFrameAvailable"/> 里用 <c>CopyFrameToVideoSurface</c> 拷进 Win2D 表面，
/// GPU 缩放一档后 <c>GetPixelBytes</c> 取回内存给二维码识别用；整条链路不落盘。
/// </para>
/// <para>
/// 线程要求：创建 / 释放 / <c>CopyFrameToVideoSurface</c> 必须在 UI 线程（播放器的 DispatcherQueue）上；
/// <c>VideoFrameAvailable</c> 是在工作线程触发的，所以取帧会先切回 UI 线程，像素读回再扔到线程池。
/// </para>
/// </summary>
internal sealed class H264StreamDecoder : IDisposable
{

    /// <summary>两次取帧的最小间隔。二维码识别不需要 30fps，压到 10fps 可以省掉大量像素拷贝。</summary>
    private const int CaptureIntervalMilliseconds = 100;

    /// <summary>交给二维码识别的最长边；超过就先用 GPU 缩小，减少读回内存的数据量。</summary>
    private const int MaxScanDimension = 1600;

    /// <summary>
    /// 样本队列积压超过这个数才考虑跳帧。1080P60 下队列常态就有 80~100 个样本（约 1.5 秒），
    /// 阈值设太小会在 B 帧流上频繁跳帧、反而把参考帧链打断；这里留出足够余量，只在管线真的落后时才跳。
    /// </summary>
    private const int MaxQueuedSamples = 600;

    /// <summary>等不到样本就返回 null，让 MediaStreamSource 正常结束，由上层重连。</summary>
    private static readonly TimeSpan SampleWaitTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 样本时间轴相对当前时钟的提前量。时间戳贴着“现在”，渲染器才不会认为每帧都迟到。
    /// </summary>
    private const int PresentationOffsetMilliseconds = 250;


    private readonly ILogger _logger;

    private readonly DispatcherQueue _dispatcherQueue;

    private readonly SampleQueue _sampleQueue = new();

    private readonly CancellationTokenSource _cancellation = new();

    private readonly Stopwatch _clock = Stopwatch.StartNew();


    private MediaPlayer? _player;

    private MediaStreamSource? _streamSource;

    private CanvasRenderTarget? _scanTarget;

    private byte[] _spsPpsAnnexB = [];

    private int _width;

    private int _height;

    private int _scanWidth;

    private int _scanHeight;

    private bool _started;

    private bool _waitingForKeyFrame = true;

    private bool _discontinuous = true;

    private bool _broken;

    private bool _disposed;

    private int _captureGate;

    private long _lastCaptureTimestamp;

    private long _lastDecodeTimestamp;

    private long _lastSampleDecodeTimestamp = -1;

    private long? _streamTimestampOffset;

    private long _frameSequence;


    /// <summary>
    /// 取到一帧可识别的画面。在后台线程触发，调用方不要碰 UI。
    /// </summary>
    public event Action<LiveVideoFrame>? FrameAvailable;

    /// <summary>
    /// 解码管线出错 / 结束，调用方应重连直播流；管线已经不能复用，必须重建。
    /// </summary>
    public event Action<Exception?>? Failed;


    public H264StreamDecoder(ILogger logger, DispatcherQueue dispatcherQueue)
    {
        _logger = logger;
        _dispatcherQueue = dispatcherQueue;
    }



    /// <summary>当前是否已有 SPS/PPS 配置。</summary>
    public bool IsConfigured => _spsPpsAnnexB.Length > 0;


    /// <summary>解码管线已经失效（MediaFailed / MediaStreamSource 已关闭），不能复用，只能重建。</summary>
    public bool IsBroken => _broken;


    /// <summary>流的分辨率（来自 SPS）。</summary>
    public int VideoWidth => _width;

    public int VideoHeight => _height;



    /// <summary>
    /// 用 AVC sequence header 初始化解码器。必须在 UI 线程调用。
    /// </summary>
    /// <param name="avcConfigurationRecord">FLV 的 AVCDecoderConfigurationRecord。</param>
    public void Configure(byte[] avcConfigurationRecord)
    {
        if (!H264SpsParser.TryParseAvcConfiguration(avcConfigurationRecord, out byte[] sps, out byte[] pps, out int width, out int height))
        {
            throw new InvalidOperationException("Can not parse the SPS/PPS of the live stream.");
        }
        if (pps.Length is 0)
        {
            throw new InvalidOperationException("The live stream has no PPS.");
        }
        _width = width;
        _height = height;
        _spsPpsAnnexB = BuildSpsPpsAnnexB(sps, pps);
    }



    /// <summary>
    /// 创建播放器并开始拉样本。必须在 UI 线程调用。
    /// </summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }
        if (_spsPpsAnnexB.Length is 0)
        {
            throw new InvalidOperationException("The decoder is not configured.");
        }
        VideoEncodingProperties properties = VideoEncodingProperties.CreateH264();
        properties.Width = (uint)_width;
        properties.Height = (uint)_height;
        VideoStreamDescriptor descriptor = new(properties);
        MediaStreamSource source = new(descriptor)
        {
            IsLive = true,
            BufferTime = TimeSpan.FromMilliseconds(400),
            CanSeek = false,
            MaxSupportedPlaybackRate = 4.0,
        };
        source.Starting += OnStreamSourceStarting;
        source.SampleRequested += OnSampleRequested;
        source.Closed += OnStreamSourceClosed;
        _streamSource = source;

        MediaPlayer player = new()
        {
            IsMuted = true,
            IsVideoFrameServerEnabled = true,
        };
        player.CommandManager.IsEnabled = false;
        player.SystemMediaTransportControls.IsEnabled = false;
        player.VideoFrameAvailable += OnVideoFrameAvailable;
        player.MediaFailed += OnMediaFailed;
        player.Source = MediaSource.CreateFromMediaStreamSource(source);
        _player = player;
        player.Play();
        _started = true;
        _logger.LogDebug("H264 decoder started, {width}x{height}.", _width, _height);
    }



    /// <summary>
    /// 投入一个刚解复用出来的视频块（可在任意线程调用）。
    /// </summary>
    public void Submit(FlvVideoChunk chunk)
    {
        if (_disposed || _broken || chunk.IsConfiguration)
        {
            return;
        }
        if (_waitingForKeyFrame)
        {
            if (!chunk.IsKeyFrame)
            {
                return;
            }
            _waitingForKeyFrame = false;
        }
        else if (chunk.IsKeyFrame && _sampleQueue.Count > MaxQueuedSamples)
        {
            // 管线真的落后了才跳帧，而且只在关键帧上跳：B 帧流中途丢样本会打断参考帧链，解码器会直接不出帧。
            _sampleQueue.Clear();
            _discontinuous = true;
            // 跳过一段数据后把时间轴重新对齐到当前时刻，否则新关键帧的 PTS 会落在“未来”，播放器要干等好几秒。
            _streamTimestampOffset = null;
        }
        // 时间轴用「流内时间戳 + 每条连接的偏移」：解码时间按 DTS 单调推进，呈现时间用 PTS（DTS + CTS）。
        if (_streamTimestampOffset is null)
        {
            long baseDecodeTimestamp = Math.Max(_clock.ElapsedMilliseconds + PresentationOffsetMilliseconds, _lastDecodeTimestamp + 1);
            _streamTimestampOffset = baseDecodeTimestamp - chunk.DtsMs;
        }
        long decodeTimestamp = chunk.DtsMs + _streamTimestampOffset.Value;
        if (decodeTimestamp <= _lastDecodeTimestamp)
        {
            decodeTimestamp = _lastDecodeTimestamp + 1;
        }
        _lastDecodeTimestamp = decodeTimestamp;
        chunk.DecodeTimestampMs = decodeTimestamp;
        long presentationTimestamp = chunk.DtsMs + chunk.CtsMs + _streamTimestampOffset.Value;
        chunk.PresentationTimestampMs = presentationTimestamp < 0 ? 0 : presentationTimestamp;
        _sampleQueue.Enqueue(chunk);
    }



    /// <summary>
    /// 直播流断开后重新接入时调用：丢掉旧样本，等下一个关键帧再解。
    /// 时间戳不能回退（同一个播放器的时间轴还在往前走），所以只丢弃样本、不重置时钟，
    /// 但下一条连接要用它自己的流内时间戳重新对齐偏移。
    /// </summary>
    public void ResetStream()
    {
        _sampleQueue.Clear();
        _waitingForKeyFrame = true;
        _discontinuous = true;
        _streamTimestampOffset = null;
    }



    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cancellation.Cancel();
        _sampleQueue.Clear();
        try
        {
            if (_player is not null)
            {
                _player.VideoFrameAvailable -= OnVideoFrameAvailable;
                _player.MediaFailed -= OnMediaFailed;
                _player.Dispose();
                _player = null;
            }
            if (_streamSource is not null)
            {
                _streamSource.Starting -= OnStreamSourceStarting;
                _streamSource.SampleRequested -= OnSampleRequested;
                _streamSource.Closed -= OnStreamSourceClosed;
                _streamSource = null;
            }
            _scanTarget?.Dispose();
            _scanTarget = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Dispose the H264 decoder");
        }
        _cancellation.Dispose();
    }



    private void OnStreamSourceStarting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args)
    {
        try
        {
            // 直播流没有起点，时间轴从 0 开始。
            args.Request.SetActualStartPosition(TimeSpan.Zero);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Set the live stream start position");
        }
    }



    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        MediaStreamSourceSampleRequest request = args.Request;
        MediaStreamSourceSampleRequestDeferral deferral = request.GetDeferral();
        _ = FillSampleAsync(request, deferral);
    }



    private async Task FillSampleAsync(MediaStreamSourceSampleRequest request, MediaStreamSourceSampleRequestDeferral deferral)
    {
        MediaStreamSample? sample = null;
        try
        {
            FlvVideoChunk? chunk = await _sampleQueue.DequeueAsync(_cancellation.Token).ConfigureAwait(false);
            if (chunk is not null)
            {
                sample = CreateSample(chunk);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fill a live video sample");
        }
        void Complete()
        {
            try
            {
                request.Sample = sample;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Assign a live video sample");
            }
            finally
            {
                deferral.Complete();
            }
        }
        if (_dispatcherQueue.HasThreadAccess)
        {
            Complete();
        }
        else if (!_dispatcherQueue.TryEnqueue(Complete))
        {
            Complete();
        }
    }



    private MediaStreamSample CreateSample(FlvVideoChunk chunk)
    {
        byte[] data = chunk.Data;
        if (chunk.IsKeyFrame && _spsPpsAnnexB.Length > 0)
        {
            // 解码器只吃 Annex-B，关键帧前面补上 SPS/PPS，重连之后也能立刻出画面。
            data = new byte[_spsPpsAnnexB.Length + chunk.Data.Length];
            _spsPpsAnnexB.CopyTo(data, 0);
            chunk.Data.CopyTo(data, _spsPpsAnnexB.Length);
        }
        // 时间戳在样本进队时按「流内时间戳 + 偏移」分配（而不是等解码器来要样本时再取当前时间），
        // 这样帧间距和真实流一致，管线不会因为自己拉得慢而越拉越慢。
        long timestamp = chunk.PresentationTimestampMs;
        long decodeTimestamp = chunk.DecodeTimestampMs;
        long duration = _lastSampleDecodeTimestamp < 0 ? 16 : Math.Clamp(decodeTimestamp - _lastSampleDecodeTimestamp, 1, 200);
        _lastSampleDecodeTimestamp = decodeTimestamp;
        var buffer = CryptographicBuffer.CreateFromByteArray(data);
        MediaStreamSample sample = MediaStreamSample.CreateFromBuffer(buffer, TimeSpan.FromMilliseconds(timestamp));
        sample.Duration = TimeSpan.FromMilliseconds(duration);
        sample.DecodeTimestamp = TimeSpan.FromMilliseconds(decodeTimestamp);
        sample.KeyFrame = chunk.IsKeyFrame;
        if (_discontinuous)
        {
            sample.Discontinuous = true;
            _discontinuous = false;
        }
        return sample;
    }



    private void OnVideoFrameAvailable(MediaPlayer sender, object args)
    {
        if (_disposed || _broken)
        {
            return;
        }
        long now = Stopwatch.GetTimestamp();
        long intervalTicks = CaptureIntervalMilliseconds * Stopwatch.Frequency / 1000;
        if (now - Interlocked.Read(ref _lastCaptureTimestamp) < intervalTicks)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _captureGate, 1, 0) != 0)
        {
            return;
        }
        if (!_dispatcherQueue.HasThreadAccess)
        {
            // CopyFrameToVideoSurface 必须在播放器所在的 UI 线程上调用。
            if (!_dispatcherQueue.TryEnqueue(() => CaptureFrame(sender)))
            {
                Interlocked.Exchange(ref _captureGate, 0);
            }
            return;
        }
        CaptureFrame(sender);
    }



    private void CaptureFrame(MediaPlayer sender)
    {
        try
        {
            Interlocked.Exchange(ref _lastCaptureTimestamp, Stopwatch.GetTimestamp());
            int width = (int)sender.PlaybackSession.NaturalVideoWidth;
            int height = (int)sender.PlaybackSession.NaturalVideoHeight;
            if (width <= 0 || height <= 0)
            {
                Interlocked.Exchange(ref _captureGate, 0);
                return;
            }
            if (_scanTarget is null || (int)_scanTarget.SizeInPixels.Width != _scanWidth || (int)_scanTarget.SizeInPixels.Height != _scanHeight)
            {
                _scanTarget?.Dispose();
                double scale = (double)MaxScanDimension / Math.Max(width, height);
                _scanWidth = scale < 1 ? Math.Max(2, (int)(width * scale)) : width;
                _scanHeight = scale < 1 ? Math.Max(2, (int)(height * scale)) : height;
                _scanTarget = new CanvasRenderTarget(CanvasDevice.GetSharedDevice(), _scanWidth, _scanHeight, 96);
            }
            CanvasRenderTarget target = _scanTarget;
            // 直接缩放到识别尺寸，省掉一次全分辨率的 GPU 拷贝。
            sender.CopyFrameToVideoSurface(target, new Rect(0, 0, _scanWidth, _scanHeight));
            int scanWidth = _scanWidth;
            int scanHeight = _scanHeight;
            long captureTimestamp = Stopwatch.GetTimestamp();
            long sequence = ++_frameSequence;
            _ = Task.Run(() => ReadBackFrame(target, scanWidth, scanHeight, sequence, captureTimestamp));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Copy a live video frame");
            Interlocked.Exchange(ref _captureGate, 0);
        }
    }



    /// <summary>
    /// GPU → CPU 读回放到线程池做（1080P 一次几毫秒，不要占 UI 线程）。
    /// 读回期间 <see cref="_captureGate"/> 保持占用，下一次取帧会自动跳过，避免并发读写同一个表面。
    /// </summary>
    private void ReadBackFrame(CanvasRenderTarget target, int width, int height, long sequence, long captureTimestamp)
    {
        try
        {
            byte[] pixels = target.GetPixelBytes();
            FrameAvailable?.Invoke(new LiveVideoFrame(pixels, width, height, sequence, captureTimestamp));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Read back a live video frame");
        }
        finally
        {
            Interlocked.Exchange(ref _captureGate, 0);
        }
    }



    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        if (_disposed)
        {
            return;
        }
        _broken = true;
        _logger.LogWarning("Live video player failed: {error} {message}", args.Error, args.ErrorMessage);
        Failed?.Invoke(args.ExtendedErrorCode ?? new InvalidOperationException(args.ErrorMessage));
    }



    private void OnStreamSourceClosed(MediaStreamSource sender, MediaStreamSourceClosedEventArgs args)
    {
        if (_disposed)
        {
            return;
        }
        _broken = true;
        _logger.LogInformation("Live media stream source closed: {reason}", args.Request.Reason);
        Failed?.Invoke(null);
    }



    private static byte[] BuildSpsPpsAnnexB(byte[] sps, byte[] pps)
    {
        byte[] result = new byte[8 + sps.Length + pps.Length];
        int index = 0;
        result[index++] = 0;
        result[index++] = 0;
        result[index++] = 0;
        result[index++] = 1;
        sps.CopyTo(result, index);
        index += sps.Length;
        result[index++] = 0;
        result[index++] = 0;
        result[index++] = 0;
        result[index++] = 1;
        pps.CopyTo(result, index);
        return result;
    }



    /// <summary>
    /// 视频样本队列。解码器按拉模型取，没有样本时用 deferral 等；等 2 秒还没有就返回 null，
    /// 让 MediaStreamSource 正常结束，由上层重连。
    /// </summary>
    private sealed class SampleQueue
    {

        private readonly Queue<FlvVideoChunk> _queue = new();

        private readonly SemaphoreSlim _gate = new(0);

        private readonly object _lock = new();


        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _queue.Count;
                }
            }
        }


        public void Enqueue(FlvVideoChunk chunk)
        {
            lock (_lock)
            {
                bool wasEmpty = _queue.Count is 0;
                _queue.Enqueue(chunk);
                if (wasEmpty)
                {
                    _gate.Release();
                }
            }
        }


        public void Clear()
        {
            lock (_lock)
            {
                _queue.Clear();
            }
        }


        public async Task<FlvVideoChunk?> DequeueAsync(CancellationToken cancellation)
        {
            while (true)
            {
                lock (_lock)
                {
                    if (_queue.Count > 0)
                    {
                        return _queue.Dequeue();
                    }
                }
                try
                {
                    if (!await _gate.WaitAsync(SampleWaitTimeout, cancellation).ConfigureAwait(false))
                    {
                        return null;
                    }
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }
        }

    }


}
