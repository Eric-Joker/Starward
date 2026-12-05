using System;

namespace Starward.Features.LiveStreamGrab.Flv;

/// <summary>
/// 从 FLV 的 AVCDecoderConfigurationRecord 里取出 SPS / PPS，并解析出画面尺寸。
/// <para>
/// 解码器只吃 Annex-B 码流，所以要把 SPS / PPS 拼成带起始码的一段字节，在关键帧前面塞进去；
/// 播放器要按真实分辨率建渲染目标，所以顺便把 SPS 里的宽高算出来。
/// </para>
/// </summary>
internal static class H264SpsParser
{

    /// <summary>
    /// 解析 AVCDecoderConfigurationRecord。
    /// </summary>
    /// <returns>是否成功解析出 SPS（至少有 SPS 才能解）。</returns>
    public static bool TryParseAvcConfiguration(ReadOnlySpan<byte> record, out byte[] sps, out byte[] pps, out int width, out int height)
    {
        sps = [];
        pps = [];
        width = 0;
        height = 0;
        // configurationVersion(1) AVCProfileIndication(1) profile_compatibility(1) AVCLevelIndication(1)
        // 6 bit lengthSizeMinusOne + 1，3 bit reserved + 5 bit numOfSequenceParameterSets
        if (record.Length < 7 || record[0] is not 1)
        {
            return false;
        }
        int index = 5;
        int spsCount = record[index++] & 0x1F;
        for (int i = 0; i < spsCount; i++)
        {
            if (index + 2 > record.Length)
            {
                return false;
            }
            int length = (record[index] << 8) | record[index + 1];
            index += 2;
            if (length <= 0 || index + length > record.Length)
            {
                return false;
            }
            if (sps.Length == 0)
            {
                sps = record.Slice(index, length).ToArray();
            }
            index += length;
        }
        if (index >= record.Length)
        {
            return false;
        }
        int ppsCount = record[index++];
        for (int i = 0; i < ppsCount; i++)
        {
            if (index + 2 > record.Length)
            {
                break;
            }
            int length = (record[index] << 8) | record[index + 1];
            index += 2;
            if (length <= 0 || index + length > record.Length)
            {
                break;
            }
            if (pps.Length == 0)
            {
                pps = record.Slice(index, length).ToArray();
            }
            index += length;
        }
        return sps.Length > 0 && TryGetSize(sps, out width, out height);
    }



    /// <summary>
    /// 解析 SPS 里的画面尺寸（含裁剪）。
    /// </summary>
    public static bool TryGetSize(ReadOnlySpan<byte> spsNal, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            // 跳过 NAL header，再按 RBSP 规则去掉防竞争字节。
            byte[] rbsp = RemoveEmulationPrevention(spsNal[1..]);
            BitReader reader = new(rbsp);
            int profileIdc = reader.ReadBits(8);
            reader.SkipBits(8); // constraint_set flags + reserved
            reader.ReadBits(8); // level_idc
            reader.ReadUe();    // seq_parameter_set_id
            int chromaFormatIdc = 1;
            bool separateColourPlane = false;
            if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                chromaFormatIdc = reader.ReadUe();
                if (chromaFormatIdc is 3)
                {
                    separateColourPlane = reader.ReadBit();
                }
                reader.ReadUe(); // bit_depth_luma_minus8
                reader.ReadUe(); // bit_depth_chroma_minus8
                reader.ReadBit(); // qpprime_y_zero_transform_bypass_flag
                if (reader.ReadBit())
                {
                    int count = chromaFormatIdc is not 3 ? 8 : 12;
                    for (int i = 0; i < count; i++)
                    {
                        if (reader.ReadBit())
                        {
                            SkipScalingList(reader, i < 6 ? 16 : 64);
                        }
                    }
                }
            }
            reader.ReadUe(); // log2_max_frame_num_minus4
            int picOrderCntType = reader.ReadUe();
            if (picOrderCntType is 0)
            {
                reader.ReadUe(); // log2_max_pic_order_cnt_lsb_minus4
            }
            else if (picOrderCntType is 1)
            {
                reader.ReadBit();    // delta_pic_order_always_zero_flag
                reader.ReadSe();     // offset_for_non_ref_pic
                reader.ReadSe();     // offset_for_top_to_bottom_field
                int cycle = reader.ReadUe();
                for (int i = 0; i < cycle; i++)
                {
                    reader.ReadSe();
                }
            }
            reader.ReadUe(); // max_num_ref_frames
            reader.ReadBit(); // gaps_in_frame_num_value_allowed_flag
            int picWidthInMbs = reader.ReadUe() + 1;
            int picHeightInMapUnits = reader.ReadUe() + 1;
            int frameMbsOnlyFlag = reader.ReadBit() ? 1 : 0;
            if (frameMbsOnlyFlag is 0)
            {
                reader.ReadBit(); // mb_adaptive_frame_field_flag
            }
            reader.ReadBit(); // direct_8x8_inference_flag
            int cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
            if (reader.ReadBit())
            {
                cropLeft = reader.ReadUe();
                cropRight = reader.ReadUe();
                cropTop = reader.ReadUe();
                cropBottom = reader.ReadUe();
            }
            int subWidthC = chromaFormatIdc switch { 1 => 2, 2 => 2, _ => 1 };
            int subHeightC = chromaFormatIdc switch { 1 => 2, 2 => 1, _ => 1 };
            if (separateColourPlane || chromaFormatIdc is 0)
            {
                subWidthC = 1;
                subHeightC = 1;
            }
            int frameHeightInMbs = (2 - frameMbsOnlyFlag) * picHeightInMapUnits;
            width = picWidthInMbs * 16 - subWidthC * (cropLeft + cropRight);
            height = frameHeightInMbs * 16 - subHeightC * (2 - frameMbsOnlyFlag) * (cropTop + cropBottom);
            return width > 0 && height > 0;
        }
        catch
        {
            width = 0;
            height = 0;
            return false;
        }
    }



    private static void SkipScalingList(BitReader reader, int size)
    {
        int lastScale = 8;
        int nextScale = 8;
        for (int i = 0; i < size; i++)
        {
            if (nextScale is not 0)
            {
                nextScale = (lastScale + reader.ReadSe() + 256) % 256;
            }
            if (nextScale is not 0)
            {
                lastScale = nextScale;
            }
        }
    }



    /// <summary>去掉 00 00 03 里的 03（RBSP 防竞争字节）。</summary>
    private static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> data)
    {
        byte[] result = new byte[data.Length];
        int count = 0;
        int zeros = 0;
        foreach (byte b in data)
        {
            if (zeros >= 2 && b is 3)
            {
                zeros = 0;
                continue;
            }
            zeros = b is 0 ? zeros + 1 : 0;
            result[count++] = b;
        }
        return result[..count];
    }



    private sealed class BitReader(byte[] data)
    {

        private readonly byte[] _data = data;

        private int _bitPosition;


        public bool ReadBit()
        {
            if (_bitPosition >= _data.Length * 8)
            {
                throw new InvalidOperationException("SPS is truncated.");
            }
            int value = (_data[_bitPosition >> 3] >> (7 - (_bitPosition & 7))) & 1;
            _bitPosition++;
            return value is 1;
        }


        public int ReadBits(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++)
            {
                value = (value << 1) | (ReadBit() ? 1 : 0);
            }
            return value;
        }


        public void SkipBits(int count) => _bitPosition += count;


        /// <summary>无符号指数哥伦布。</summary>
        public int ReadUe()
        {
            int leadingZeros = 0;
            while (!ReadBit())
            {
                leadingZeros++;
                if (leadingZeros > 31)
                {
                    throw new InvalidOperationException("Invalid exp-golomb code.");
                }
            }
            if (leadingZeros is 0)
            {
                return 0;
            }
            return (1 << leadingZeros) - 1 + ReadBits(leadingZeros);
        }


        /// <summary>有符号指数哥伦布。</summary>
        public int ReadSe()
        {
            int value = ReadUe();
            return (value & 1) is 1 ? (value + 1) / 2 : -(value / 2);
        }

    }


}
