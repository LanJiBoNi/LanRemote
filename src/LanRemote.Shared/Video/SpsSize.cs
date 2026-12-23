namespace LanRemote.Shared.Video;

/// <summary>
/// 从一段 Annex-B 访问单元里读出编码分辨率（H.264 SPS / HEVC SPS）。
///
/// 为什么客户端必须有这个：解码器是按"固定帧字节数"从 ffmpeg 的 stdout 读裸 BGRA 的
/// （解码器 ReadLoop 一次读 outW×outH×4 字节）。
/// 一旦被控端真的换了分辨率而本端还没重建解码器，读指针就永久错位——
/// 每帧差几行像素，画面从此整片斜纹/花块，直到断链重连。
/// 以前只能靠 DisplayInfo 消息去重建，消息晚到或没发，用户看到的就是"切完分辨率花屏"。
/// 这里在每一张 IDR 上核对一次真实尺寸，对不上就当场重建，不依赖任何外部消息。
/// </summary>
public static class SpsSize
{
    /// <summary>解析成功返回编码宽高；不是 SPS / 解析失败返回 null。</summary>
    public static (int Width, int Height)? Parse(ReadOnlySpan<byte> annexB)
    {
        int spsStart = -1;
        bool hevc = false;

        for (int i = 0; i + 4 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0 || annexB[i + 2] != 1) continue;

            int nalType = annexB[i + 3] & 0x1F;
            int hevcType = (annexB[i + 3] >> 1) & 0x3F;

            if (nalType == 7)
            {
                spsStart = i + 3;      // 从 NAL 头（0x67）开始：H.264 的 SPS 解析要读这个字节
                hevc = false;
                break;
            }

            if (hevcType == 33)
            {
                spsStart = i + 5;      // HEVC 的 NAL 头占 2 字节
                hevc = true;
                break;
            }
        }

        if (spsStart < 0 || spsStart >= annexB.Length) return null;

        int end = annexB.Length;
        for (int i = spsStart; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 1)
            {
                end = i;
                break;
            }
        }

        // 去掉防竞争字节（00 00 03）
        var rbsp = new byte[end - spsStart];
        int n = 0, zeros = 0;
        for (int i = spsStart; i < end; i++)
        {
            byte b = annexB[i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }

            rbsp[n++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }

        if (n == 0) return null;
        return hevc ? ParseHevc(rbsp, n) : ParseH264(rbsp, n);
    }

    private static (int Width, int Height)? ParseH264(byte[] rbsp, int length)
    {
        try
        {
            var r = new BitReader(rbsp, length);
            r.ReadBits(8);              // nal header
            uint profile = r.ReadBits(8);
            r.ReadBits(8);              // constraint flags
            r.ReadBits(8);              // level

            uint chromaFormat = 1;
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                chromaFormat = r.ReadUe();
                if (chromaFormat == 3) r.ReadBit();     // separate_colour_plane_flag
                r.ReadUe();                              // bit_depth_luma_minus8
                r.ReadUe();                              // bit_depth_chroma_minus8
                r.ReadBit();                             // qpprime_y_zero_transform_bypass_flag
                if (r.ReadBit() == 1)                    // seq_scaling_matrix_present_flag
                {
                    int count = chromaFormat != 3 ? 8 : 12;
                    for (int i = 0; i < count; i++)
                    {
                        if (r.ReadBit() == 1) SkipScalingList(r, i < 6 ? 16 : 64);
                    }
                }
            }

            r.ReadUe();                 // log2_max_frame_num_minus4
            uint pocType = r.ReadUe();
            if (pocType == 0)
            {
                r.ReadUe();
            }
            else if (pocType == 1)
            {
                r.ReadBit();
                r.ReadSe();
                r.ReadSe();
                uint count = r.ReadUe();
                for (int i = 0; i < count; i++) r.ReadSe();
            }

            r.ReadUe();                 // max_num_ref_frames
            r.ReadBit();                // gaps_in_frame_num_value_allowed_flag

            uint widthMbs = r.ReadUe() + 1;
            uint heightMapUnits = r.ReadUe() + 1;
            bool frameMbsOnly = r.ReadBit() == 1;
            if (!frameMbsOnly) r.ReadBit();
            r.ReadBit();                // direct_8x8_inference_flag

            uint cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
            if (r.ReadBit() == 1)
            {
                cropLeft = r.ReadUe();
                cropRight = r.ReadUe();
                cropTop = r.ReadUe();
                cropBottom = r.ReadUe();
            }

            uint cropUnitX = chromaFormat == 0 ? 1u : (chromaFormat == 3 ? 1u : 2u);
            uint subHeight = frameMbsOnly ? 1u : 2u;
            uint cropUnitY = cropUnitX * subHeight;

            int width = (int)(widthMbs * 16 - (cropLeft + cropRight) * cropUnitX);
            int height = (int)(heightMapUnits * subHeight * 16 - (cropTop + cropBottom) * cropUnitY);
            return width > 0 && height > 0 ? (width, height) : null;
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height)? ParseHevc(byte[] rbsp, int length)
    {
        try
        {
            var r = new BitReader(rbsp, length);
            r.ReadBits(4);              // sps_video_parameter_set_id
            uint maxSubLayersMinus1 = r.ReadBits(3);
            r.ReadBit();                // sps_temporal_id_nesting_flag

            // profile_tier_level(1, maxSubLayersMinus1)
            r.ReadBits(2);              // profile_space
            r.ReadBit();                // tier_flag
            r.ReadBits(5);              // profile_idc
            r.ReadBits(32);             // profile_compatibility_flags
            r.ReadBits(48);             // constraint flags（48 位，旧实现少读 4 位会整体错位）
            r.ReadBits(8);              // level_idc

            // 多子层码流结构复杂，不在这里硬解析：交给 DisplayInfo 尺寸兜底
            if (maxSubLayersMinus1 > 0) return null;

            r.ReadUe();                 // sps_seq_parameter_set_id
            uint chromaFormat = r.ReadUe();
            if (chromaFormat == 3) r.ReadBit();

            uint codedWidth = r.ReadUe();
            uint codedHeight = r.ReadUe();
            int width = (int)codedWidth;
            int height = (int)codedHeight;

            // HEVC 允许按编码对齐把宽高向上补齐（如 1360×768 编成 1376×768），
            // 真实显示尺寸必须再减去 conformance window 的裁剪偏移。
            // 旧实现漏读这一段，把 1360 误判成 1376，解码按 1376 行宽读 1360 的裸帧直接斜纹。
            if (r.ReadBit() == 1)
            {
                uint left = r.ReadUe();
                uint right = r.ReadUe();
                uint top = r.ReadUe();
                uint bottom = r.ReadUe();
                uint subWidth = chromaFormat is 1 or 2 ? 2u : 1u;
                uint subHeight = chromaFormat == 1 ? 2u : 1u;
                width -= (int)((left + right) * subWidth);
                height -= (int)((top + bottom) * subHeight);
            }

            return width > 0 && height > 0 ? (width, height) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SkipScalingList(BitReader r, int size)
    {
        int lastScale = 8, nextScale = 8;
        for (int i = 0; i < size; i++)
        {
            if (nextScale != 0)
            {
                int delta = r.ReadSe();
                nextScale = (lastScale + delta + 256) % 256;
            }

            lastScale = nextScale == 0 ? lastScale : nextScale;
        }
    }

    private struct BitReader
    {
        private readonly byte[] _data;
        private readonly int _length;
        private int _pos;

        public BitReader(byte[] data, int length)
        {
            _data = data;
            _length = length;
            _pos = 0;
        }

        public uint ReadBit()
        {
            if ((_pos >> 3) >= _length) throw new InvalidOperationException("码流结束");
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

        public uint ReadUe()
        {
            int zeros = 0;
            while (ReadBit() == 0)
            {
                if (++zeros > 32) throw new InvalidOperationException("exp-golomb 越界");
            }

            return zeros == 0 ? 0u : (uint)((1L << zeros) - 1 + ReadBits(zeros));
        }

        public int ReadSe()
        {
            uint value = ReadUe();
            return (value & 1) != 0 ? (int)((value + 1) / 2) : -(int)(value / 2);
        }
    }
}
