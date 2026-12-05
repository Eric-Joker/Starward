using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.LiveStreamGrab.Flv;

/// <summary>
/// 增量 FLV 解复用器：从 B 站 http-flv 直播流里只抠 H.264 视频，音频与脚本 tag 直接丢弃。
/// <para>
/// 输出的第一个元素是 AVC sequence header（<see cref="FlvVideoChunk.IsConfiguration"/> 为 true，
/// <see cref="FlvVideoChunk.Data"/> 是完整的 AVCDecoderConfigurationRecord），
/// 之后每个元素是一个访问单元（Annex-B，带 4 字节起始码）以及它是否关键帧。
/// </para>
/// <para>
/// 直播流没有文件尾，读不满一个完整 tag 就说明连接断了，直接结束枚举，由上层重连。
/// 全程不落盘，只在内存里保留当前 tag 的数据；4K/HDR 的关键帧 tag 可能超过 100KB，缓冲区按需扩容。
/// </para>
/// </summary>
internal sealed class FlvDemuxer
{

    private readonly int _readBufferSize;


    /// <param name="readBufferSize">单次从网络读取的块大小，默认 64 KiB。</param>
    public FlvDemuxer(int readBufferSize = 64 * 1024)
    {
        _readBufferSize = Math.Max(4096, readBufferSize);
    }



    /// <summary>
    /// 解析 <paramref name="stream"/> 直到连接结束或取消。
    /// </summary>
    public async IAsyncEnumerable<FlvVideoChunk> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        byte[] readBuffer = ArrayPool<byte>.Shared.Rent(_readBufferSize);
        byte[]? tagBuffer = null;
        try
        {
            FlvReader reader = new(stream, readBuffer, _readBufferSize);
            if (!await ReadHeaderAsync(reader, cancellation).ConfigureAwait(false))
            {
                yield break;
            }
            // AVCC 的 NALU 长度字段宽度，从 sequence header 里读；默认 4。
            int naluLengthSize = 4;
            while (true)
            {
                ReadOnlyMemory<byte> header = await reader.ReadExactlyAsync(11, cancellation).ConfigureAwait(false);
                if (header.Length < 11)
                {
                    yield break;
                }
                int tagType = header.Span[0];
                int dataSize = (header.Span[1] << 16) | (header.Span[2] << 8) | header.Span[3];
                // 时间戳 = 高 8 位(byte7) | 低 24 位(byte4..6, 大端)
                int timestamp = (header.Span[7] << 24) | (header.Span[4] << 16) | (header.Span[5] << 8) | header.Span[6];
                if (dataSize < 0 || dataSize > 16 * 1024 * 1024)
                {
                    throw new InvalidDataException($"Invalid FLV tag size {dataSize}.");
                }
                if (dataSize > 0)
                {
                    tagBuffer = EnsureBuffer(tagBuffer, dataSize);
                    await reader.ReadIntoAsync(tagBuffer.AsMemory(0, dataSize), cancellation).ConfigureAwait(false);
                }
                ReadOnlyMemory<byte> previousTagSize = await reader.ReadExactlyAsync(4, cancellation).ConfigureAwait(false);
                if (previousTagSize.Length < 4)
                {
                    yield break;
                }
                int expected = (previousTagSize.Span[0] << 24) | (previousTagSize.Span[1] << 16) | (previousTagSize.Span[2] << 8) | previousTagSize.Span[3];
                if (expected != 11 + dataSize)
                {
                    // 位置错位了，后面全是垃圾数据，交给上层重连。
                    throw new InvalidDataException($"Invalid FLV previous tag size {expected}, expected {11 + dataSize}.");
                }
                if (tagType is not 9 || dataSize < 5)
                {
                    continue;
                }
                byte[] tag = tagBuffer!;
                // 视频 tag：第 1 字节高 4 位帧类型、低 4 位编码 id（7 = AVC）；
                // 第 2 字节 AVCPacketType（0 = sequence header，1 = NALU，2 = end of sequence）；
                // 第 3~5 字节是有符号 24 位 composition time。
                byte frameAndCodec = tag[0];
                if ((frameAndCodec & 0x0F) is not 7)
                {
                    // 不是 AVC（服务端给了 HEVC），上层应该换一个播放地址。
                    throw new NotSupportedException("The live stream is not H.264/AVC.");
                }
                int avcPacketType = tag[1];
                bool keyFrame = (frameAndCodec >> 4) is 1;
                if (avcPacketType is 0)
                {
                    byte[] record = new byte[dataSize - 5];
                    Buffer.BlockCopy(tag, 5, record, 0, record.Length);
                    if (record.Length > 4)
                    {
                        naluLengthSize = (record[4] & 0x03) + 1;
                    }
                    yield return FlvVideoChunk.CreateConfiguration(record);
                    continue;
                }
                if (avcPacketType is not 1)
                {
                    continue;
                }
                int compositionTime = (tag[2] << 16) | (tag[3] << 8) | tag[4];
                if ((compositionTime & 0x800000) != 0)
                {
                    compositionTime |= unchecked((int)0xFF000000);
                }
                byte[] annexB = ConvertAvccToAnnexB(tag.AsSpan(5, dataSize - 5), naluLengthSize, out int nalCount);
                if (nalCount is 0)
                {
                    continue;
                }
                yield return FlvVideoChunk.CreateSample(annexB, keyFrame, timestamp, compositionTime);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
            if (tagBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(tagBuffer);
            }
        }
    }



    private static async Task<bool> ReadHeaderAsync(FlvReader reader, CancellationToken cancellation)
    {
        ReadOnlyMemory<byte> header = await reader.ReadExactlyAsync(9, cancellation).ConfigureAwait(false);
        if (header.Length < 9 || header.Span[0] is not (byte)'F' || header.Span[1] is not (byte)'L' || header.Span[2] is not (byte)'V')
        {
            return false;
        }
        int dataOffset = (header.Span[5] << 24) | (header.Span[6] << 16) | (header.Span[7] << 8) | header.Span[8];
        int extra = dataOffset - 9;
        if (extra > 0)
        {
            await reader.ReadExactlyAsync(extra, cancellation).ConfigureAwait(false);
        }
        // PreviousTagSize0
        await reader.ReadExactlyAsync(4, cancellation).ConfigureAwait(false);
        return true;
    }



    private static byte[] EnsureBuffer(byte[]? buffer, int size)
    {
        if (buffer is null || buffer.Length < size)
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            buffer = ArrayPool<byte>.Shared.Rent(size);
        }
        return buffer;
    }



    /// <summary>
    /// AVCC（长度前缀）转 Annex-B（4 字节起始码）。直播流里 NALU 之间没有防竞争字节变化，直接搬运。
    /// </summary>
    private static byte[] ConvertAvccToAnnexB(ReadOnlySpan<byte> avcc, int naluLengthSize, out int nalCount)
    {
        nalCount = 0;
        int total = 0;
        ReadOnlySpan<byte> scan = avcc;
        while (scan.Length >= naluLengthSize)
        {
            int length = ReadLength(scan, naluLengthSize);
            scan = scan[naluLengthSize..];
            if (length <= 0 || length > scan.Length)
            {
                break;
            }
            scan = scan[length..];
            total += 4 + length;
            nalCount++;
        }
        if (nalCount is 0)
        {
            return [];
        }
        byte[] result = new byte[total];
        Span<byte> destination = result;
        ReadOnlySpan<byte> source = avcc;
        for (int i = 0; i < nalCount; i++)
        {
            int length = ReadLength(source, naluLengthSize);
            source = source[naluLengthSize..];
            destination[0] = 0;
            destination[1] = 0;
            destination[2] = 0;
            destination[3] = 1;
            source[..length].CopyTo(destination[4..]);
            destination = destination[(4 + length)..];
            source = source[length..];
        }
        return result;
    }



    private static int ReadLength(ReadOnlySpan<byte> data, int lengthSize)
    {
        int value = 0;
        for (int i = 0; i < lengthSize; i++)
        {
            value = (value << 8) | data[i];
        }
        return value;
    }



    /// <summary>
    /// 把 <see cref="Stream"/> 包装成「要多少读多少」的读取器，网络流的 Read 可能只返回一小段。
    /// </summary>
    private sealed class FlvReader
    {

        private readonly Stream _stream;

        private readonly byte[] _buffer;

        private readonly int _bufferSize;

        private int _position;

        private int _length;


        public FlvReader(Stream stream, byte[] buffer, int bufferSize)
        {
            _stream = stream;
            _buffer = buffer;
            _bufferSize = bufferSize;
        }


        /// <summary>
        /// 读满 <paramref name="count"/> 字节；连接结束（EOF）时返回读到的短数据，由调用方判断。
        /// 返回值指向内部缓冲区，下一次调用前有效。
        /// </summary>
        public async ValueTask<ReadOnlyMemory<byte>> ReadExactlyAsync(int count, CancellationToken cancellation)
        {
            if (count <= 0)
            {
                return ReadOnlyMemory<byte>.Empty;
            }
            if (count > _bufferSize)
            {
                throw new ArgumentOutOfRangeException(nameof(count), count, "Tag header is larger than the read buffer.");
            }
            if (_length - _position < count)
            {
                int remaining = _length - _position;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(_buffer, _position, _buffer, 0, remaining);
                }
                int total = remaining;
                _position = 0;
                _length = remaining;
                while (total < count)
                {
                    int read = await _stream.ReadAsync(_buffer.AsMemory(total, _bufferSize - total), cancellation).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        _length = total;
                        return _buffer.AsMemory(0, total);
                    }
                    total += read;
                }
                _length = total;
            }
            ReadOnlyMemory<byte> result = _buffer.AsMemory(_position, count);
            _position += count;
            return result;
        }



        /// <summary>
        /// 把 <paramref name="destination"/> 填满；连接结束时返回实际读到的长度（可能不足）。
        /// 用于体积可能很大的 tag 数据，不走内部缓冲区。
        /// </summary>
        public async ValueTask<int> ReadIntoAsync(Memory<byte> destination, CancellationToken cancellation)
        {
            int copied = 0;
            int buffered = _length - _position;
            if (buffered > 0)
            {
                int take = Math.Min(buffered, destination.Length);
                _buffer.AsMemory(_position, take).CopyTo(destination);
                _position += take;
                copied = take;
            }
            while (copied < destination.Length)
            {
                int read = await _stream.ReadAsync(destination[copied..], cancellation).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }
                copied += read;
            }
            return copied;
        }

    }


}



/// <summary>FLV 里解析出来的一个视频块。</summary>
internal sealed class FlvVideoChunk
{

    /// <summary>AVC sequence header（AVCDecoderConfigurationRecord）时 <see cref="IsConfiguration"/> 为 true。</summary>
    public bool IsConfiguration { get; private init; }

    /// <summary>配置时为 AVCDecoderConfigurationRecord；样本时为 Annex-B 访问单元。</summary>
    public byte[] Data { get; private init; } = [];

    public bool IsKeyFrame { get; private init; }

    /// <summary>流内解码时间戳（FLV tag 上的 timestamp）。B 帧流里解码顺序 == 到达顺序。</summary>
    public long DtsMs { get; private init; }

    /// <summary>流内 composition time（PTS - DTS，毫秒）；有 B 帧时不为 0。</summary>
    public long CtsMs { get; private init; }

    /// <summary>流内呈现时间戳（DTS + CTS）。</summary>
    public long TimestampMs => DtsMs + CtsMs;

    /// <summary>解码器分配的呈现时间戳（毫秒，= 流内 PTS + 偏移；B 帧流里在解码顺序上可能前后跳）。</summary>
    public long PresentationTimestampMs { get; set; }

    /// <summary>解码器分配的解码时间戳（毫秒，按 DTS 单调递增）。</summary>
    public long DecodeTimestampMs { get; set; }



    public static FlvVideoChunk CreateConfiguration(byte[] record) => new()
    {
        IsConfiguration = true,
        Data = record,
    };



    public static FlvVideoChunk CreateSample(byte[] annexB, bool keyFrame, long dtsMs, long ctsMs) => new()
    {
        Data = annexB,
        IsKeyFrame = keyFrame,
        DtsMs = dtsMs,
        CtsMs = ctsMs,
    };

}
