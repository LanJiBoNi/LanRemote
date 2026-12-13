namespace LanRemote.TestSuite;

/// <summary>
/// 从 Annex-B 码流里解析 SPS，取出编码分辨率。
/// 这是验证“端侧缩放是否真的生效”的硬证据：带宽和帧数都可能骗人，SPS 不会。
/// 同时支持 H.264（NAL type 7）与 H.265/HEVC（NAL type 33）。
/// </summary>
public static class SpsParser
{
    public static (int Width, int Height)? Parse(byte[] annexB)
    {
        int spsStart = -1;
        int spsEnd = annexB.Length;
        int codec = 0; // 0=H264, 1=HEVC

        for (int i = 0; i + 4 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0 || annexB[i + 2] != 1) continue;

            int nalType = annexB[i + 3] & 0x1F;
            // HEVC：NAL 头第 1 字节高 2 位是 forbidden_zero_bit / nal_unit_type(6 bit)
            int hevcType = (annexB[i + 3] >> 1) & 0x3F;

            if (nalType == 7)
            {
                spsStart = i + 4;
                codec = 0;
                break;
            }
            if (hevcType == 33) // HEVC SPS_NUT：NAL 头占 2 字节，RBSP 从第 3 字节起
            {
                spsStart = i + 5;
                codec = 1;
                break;
            }
        }

        if (spsStart < 0) return null;

        // 截到下一个 start code 或结尾，并去掉防竞争字节
        int end = annexB.Length;
        for (int i = spsStart; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 1)
            {
                end = i;
                break;
            }
        }

        var rbsp = new List<byte>(end - spsStart);
        int zeros = 0;
        for (int i = spsStart; i < end; i++)
        {
            byte b = annexB[i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            rbsp.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return codec == 1 ? ParseHevc(rbsp.ToArray()) : ParseH264(rbsp.ToArray());
    }

    private static (int, int)? ParseH264(byte[] rbsp)
    {
        try
        {
            var reader = new BitReader(rbsp);
            reader.ReadBits(8); // nal header
            uint profile = reader.ReadBits(8);
            reader.ReadBits(8); // constraint flags
            reader.ReadBits(8); // level

            uint chromaFormat = 1;
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                chromaFormat = reader.ReadUe();
                if (chromaFormat == 3) reader.ReadBit(); // separate_colour_plane_flag
                reader.ReadUe(); // bit_depth_luma_minus8
                reader.ReadUe(); // bit_depth_chroma_minus8
                reader.ReadBit(); // qpprime_y_zero_transform_bypass_flag
                if (reader.ReadBit() == 1) // seq_scaling_matrix_present_flag
                {
                    int count = chromaFormat != 3 ? 8 : 12;
                    for (int i = 0; i < count; i++)
                    {
                        if (reader.ReadBit() == 1) SkipScalingList(reader, i < 6 ? 16 : 64);
                    }
                }
            }

            reader.ReadUe(); // log2_max_frame_num_minus4
            uint picOrderCntType = reader.ReadUe();
            if (picOrderCntType == 0)
            {
                reader.ReadUe();
            }
            else if (picOrderCntType == 1)
            {
                reader.ReadBit();
                reader.ReadSe();
                reader.ReadSe();
                uint count = reader.ReadUe();
                for (int i = 0; i < count; i++) reader.ReadSe();
            }

            reader.ReadUe(); // max_num_ref_frames
            reader.ReadBit(); // gaps_in_frame_num_value_allowed_flag

            uint widthMbs = reader.ReadUe() + 1;
            uint heightMapUnits = reader.ReadUe() + 1;
            bool frameMbsOnly = reader.ReadBit() == 1;
            if (!frameMbsOnly) reader.ReadBit(); // mb_adaptive_frame_field_flag
            reader.ReadBit(); // direct_8x8_inference_flag

            uint cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
            if (reader.ReadBit() == 1)
            {
                cropLeft = reader.ReadUe();
                cropRight = reader.ReadUe();
                cropTop = reader.ReadUe();
                cropBottom = reader.ReadUe();
            }

            uint cropUnitX = chromaFormat == 0 ? 1u : (chromaFormat == 3 ? 1u : 2u);
            uint subHeight = frameMbsOnly ? 1u : 2u;
            uint cropUnitY = cropUnitX * subHeight;

            int width = (int)(widthMbs * 16 - (cropLeft + cropRight) * cropUnitX);
            int height = (int)(heightMapUnits * subHeight * 16 - (cropTop + cropBottom) * cropUnitY);

            if (width <= 0 || height <= 0) return null;
            return (width, height);
        }
        catch
        {
            return null;
        }
    }

    private static (int, int)? ParseHevc(byte[] rbsp)
    {
        try
        {
            var reader = new BitReader(rbsp);

            // HEVC SPS 去掉 2 字节 NAL 头后起始：sps_video_parameter_set_id 等
            reader.ReadBits(4); // sps_video_parameter_set_id
            uint maxSubLayersMinus1 = reader.ReadBits(3);
            reader.ReadBit(); // sps_temporal_id_nesting_flag

            // profile_tier_level(1, maxSubLayersMinus1)
            reader.ReadBits(2);  // profile_space
            reader.ReadBit();    // tier_flag
            reader.ReadBits(5);  // profile_idc
            reader.ReadBits(32); // profile_compatibility_flag[31..0]
            reader.ReadBit();     // progressive_source_flag
            reader.ReadBit();     // interlaced_source_flag
            reader.ReadBit();     // non_packed_constraint_flag
            reader.ReadBit();     // frame_only_constraint_flag
            reader.ReadBits(44);  // reserved_zero_44bits
            reader.ReadBits(8);   // level_idc

            // 子层 present/level 标志：单流（maxSubLayersMinus1=0）没有这段；
            // 多子层码流结构复杂，工装不强行解析，返回 null 走 ack 尺寸兜底。
            if (maxSubLayersMinus1 > 0) return null;

            reader.ReadUe(); // sps_seq_parameter_set_id
            uint chromaFormat = reader.ReadUe();
            if (chromaFormat == 3) reader.ReadBit(); // separate_colour_plane_flag

            uint width = reader.ReadUe();
            uint height = reader.ReadUe();

            if (width <= 0 || height <= 0) return null;
            return ((int)width, (int)height);
        }
        catch
        {
            return null;
        }
    }

    private static void SkipScalingList(BitReader reader, int size)
    {
        int lastScale = 8;
        int nextScale = 8;
        for (int j = 0; j < size; j++)
        {
            if (nextScale != 0)
            {
                int delta = reader.ReadSe();
                nextScale = (lastScale + delta + 256) % 256;
            }
            lastScale = nextScale == 0 ? lastScale : nextScale;
        }
    }

    private sealed class BitReader
    {
        private readonly byte[] _data;
        private int _pos;

        public BitReader(byte[] data) => _data = data;

        public uint ReadBit()
        {
            if ((_pos >> 3) >= _data.Length) throw new InvalidOperationException("码流结束");
            uint bit = (uint)((_data[_pos >> 3] >> (7 - (_pos & 7))) & 1);
            _pos++;
            return bit;
        }

        public uint ReadBits(int count)
        {
            uint value = 0;
            for (int i = 0; i < count; i++) value = (value << 1) | ReadBit();
            return value;
        }

        /// <summary>无符号指数哥伦布编码。</summary>
        public uint ReadUe()
        {
            int zeros = 0;
            while (ReadBit() == 0)
            {
                zeros++;
                if (zeros > 32) throw new InvalidOperationException("exp-golomb 越界");
            }

            if (zeros == 0) return 0;
            return (uint)((1L << zeros) - 1 + ReadBits(zeros));
        }

        /// <summary>有符号指数哥伦布编码。</summary>
        public int ReadSe()
        {
            uint value = ReadUe();
            return (value & 1) != 0 ? (int)((value + 1) / 2) : -(int)(value / 2);
        }
    }
}
