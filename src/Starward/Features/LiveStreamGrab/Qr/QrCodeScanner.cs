using Starward.Features.LiveStreamGrab.Decode;
using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading.Tasks;
using ZXingCpp;

namespace Starward.Features.LiveStreamGrab.Qr;

/// <summary>
/// 二维码识别。用 ZXingCpp（原生 zxing-cpp 绑定）只识别 QR Code。
/// <para>
/// 输入是解码器给的一帧 BGRA 画面；先并行转灰度（ZXing 用亮度就够，灰度图只有四分之一大小），再交给原生解码器。
/// 帧本身由调用方在识别结束后丢弃，这里不保留任何像素。
/// </para>
/// </summary>
internal sealed class QrCodeScanner
{

    private readonly BarcodeReader _reader;


    public QrCodeScanner()
    {
        _reader = new BarcodeReader
        {
            Formats = BarcodeFormats.List(BarcodeFormat.QRCode),
            // 直播画面里的二维码是完整清晰的静态图，不需要反转/旋转/降噪这些穷举，越快越好。
            TryHarder = false,
            TryRotate = false,
            TryInvert = false,
            TryDownscale = false,
            TryDenoise = false,
            IsPure = false,
            MaxNumberOfSymbols = 1,
        };
    }



    /// <summary>
    /// 识别一帧里的二维码。返回识别耗时，供界面上显示处理延迟。
    /// </summary>
    /// <param name="frame">解码器给的画面（BGRA）。</param>
    /// <param name="qrCode">第一个识别到的二维码文本。</param>
    /// <param name="milliseconds">从开始转灰度到识别结束的耗时。</param>
    public bool TryScan(LiveVideoFrame frame, out string? qrCode, out double milliseconds)
    {
        return TryScanBgra(frame.Pixels, frame.Width, frame.Height, out qrCode, out milliseconds);
    }



    /// <summary>
    /// 识别一张 BGRA 图片里的二维码。
    /// </summary>
    public bool TryScanBgra(byte[] pixels, int width, int height, out string? qrCode, out double milliseconds)
    {
        long start = Stopwatch.GetTimestamp();
        qrCode = null;
        if (width <= 0 || height <= 0 || pixels.Length < width * height * 4)
        {
            milliseconds = 0;
            return false;
        }
        byte[] gray = ArrayPool<byte>.Shared.Rent(width * height);
        try
        {
            BgraToGray(pixels, gray, width, height);
            foreach (Barcode barcode in _reader.Read(gray, width, height, ImageFormat.Lum, width))
            {
                try
                {
                    qrCode = barcode.Text;
                }
                finally
                {
                    barcode.Dispose();
                }
                if (!string.IsNullOrWhiteSpace(qrCode))
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(gray);
            milliseconds = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        }
        return !string.IsNullOrWhiteSpace(qrCode);
    }



    /// <summary>
    /// BGRA → 亮度（BT.601 定点近似）。按行并行，1080p 一帧不到 1ms。
    /// </summary>
    private static void BgraToGray(byte[] bgra, byte[] gray, int width, int height)
    {
        if (height >= 256)
        {
            Parallel.For(0, height, y =>
            {
                int source = y * width * 4;
                int destination = y * width;
                for (int x = 0; x < width; x++)
                {
                    int b = bgra[source];
                    int g = bgra[source + 1];
                    int r = bgra[source + 2];
                    gray[destination + x] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                    source += 4;
                }
            });
        }
        else
        {
            int source = 0;
            int destination = 0;
            for (int i = 0; i < width * height; i++)
            {
                int b = bgra[source];
                int g = bgra[source + 1];
                int r = bgra[source + 2];
                gray[destination + i] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                source += 4;
            }
        }
    }


}
