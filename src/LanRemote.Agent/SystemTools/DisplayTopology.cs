using System.Runtime.InteropServices;
using LanRemote.Agent.Capture;
using LanRemote.Shared;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 显示拓扑切换（CCD / SetDisplayConfig）。
///
/// 为什么必须有这一层：只用 ChangeDisplaySettingsEx(dev, null) 去"摘掉"物理屏，
/// Windows 会在 0.6 秒内把它自动挂回来（2026-12-11 在 MENGYAN 上连摘 4 次，全被挂回）。
/// 真正生效的做法是**一次提交整份拓扑**：目标屏 active 且桌面原点在 (0,0)，其余 path 全部 inactive。
///
/// 2026-12-11 在 MENGYAN 上实测，踩齐三条铁律（这三条是 rc=87 的全部原因，缺一不可）：
///   1) 查询用 QDC_ALL_PATHS | QDC_VIRTUAL_MODE_AWARE(0x11)，提交就必须带 SDC_VIRTUAL_MODE_AWARE(0x8000)，
///      否则一律 ERROR_INVALID_PARAMETER(87)——哪怕把查出来的配置原样回灌都会被拒；
///   2) SDC_VALIDATE(0x40) 跟"提交整份配置"一起用同样必被拒，所以不做预校验，
///      改成先保存原拓扑、失败立刻回灌，用回滚代替 validate；
///   3) 只留一块屏时，它的 source 模式位置必须是 (0,0)。虚拟屏平时排在物理屏左边（-2880,0），
///      只清掉物理屏 active 会让"桌面原点悬空"，一样 87。把该 source 所有源模式位置补正到 0,0 后 rc=0。
///      验证结果：进入 rc=0（活动输出只剩 \\.\DISPLAY86），恢复原始拓扑 rc=0。
/// </summary>
public static class DisplayTopology
{
    private const uint QDC_ALL_PATHS = 0x00000001;
    private const uint QDC_VIRTUAL_MODE_AWARE = 0x00000010;

    private const uint SDC_TOPOLOGY_EXTEND = 0x00000004;
    private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
    private const uint SDC_APPLY = 0x00000080;
    private const uint SDC_SAVE_TO_DATABASE = 0x00000200;
    private const uint SDC_ALLOW_CHANGES = 0x00000400;
    private const uint SDC_FORCE_MODE_ENUMERATION = 0x00001000;
    private const uint SDC_VIRTUAL_MODE_AWARE = 0x00008000;

    // 带上 0x8000 才有资格提交；其余按"最啰嗦 → 最干净"排，通常第一档就过。
    private static readonly uint[] FlagSets =
    {
        SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_APPLY | SDC_VIRTUAL_MODE_AWARE | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES,   // 0x84A0
        SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_APPLY | SDC_VIRTUAL_MODE_AWARE | SDC_ALLOW_CHANGES,                            // 0x84A0 去掉存库
        SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_APPLY | SDC_VIRTUAL_MODE_AWARE,                                                // 0x80A0
        SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_APPLY | SDC_VIRTUAL_MODE_AWARE | SDC_FORCE_MODE_ENUMERATION,                   // 0x90A0
    };

    private const uint PathActive = 0x00000001;
    private const uint ModeSource = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public Rational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public SourceInfo Source;
        public TargetInfo Target;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourceMode
    {
        public uint Width;
        public uint Height;
        public uint PixelFormat;
        public int PositionX;
        public int PositionY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SignalRegion
    {
        public uint Cx;
        public uint Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoSignalInfo
    {
        public ulong PixelRate;
        public Rational HSyncFreq;
        public Rational VSyncFreq;
        public SignalRegion ActiveSize;
        public SignalRegion TotalSize;
        public uint AdditionalSignalInfo;
        public uint ScanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TargetMode
    {
        public VideoSignalInfo Signal;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)] public uint InfoType;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid AdapterId;
        [FieldOffset(16)] public SourceMode Source;
        [FieldOffset(16)] public TargetMode Target;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string GdiDeviceName;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray,
        ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint numPathArrayElements, [In] PathInfo[] pathArray,
        uint numModeInfoArrayElements, [In] ModeInfo[] modeInfoArray, uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName deviceName);

    private static readonly object Gate = new();

    // 整份拓扑原样存下来：退出时原样回灌，比"按分辨率重建一份"稳得多。
    private static PathInfo[]? _savedPaths;
    private static ModeInfo[]? _savedModes;

    /// <summary>进入虚拟屏之前那块物理屏（日志/兜底用）。</summary>
    public sealed record SavedDisplay(string DeviceName, int Width, int Height, int RefreshHz, int X, int Y);

    public static SavedDisplay? Saved { get; private set; }

    /// <summary>把当前拓扑整份存下来（退出时原样回灌）。</summary>
    public static SavedDisplay? SavePhysical(string? exceptDevice = null)
    {
        lock (Gate)
        {
            Saved = null;
            if (!TryQuery(out var paths, out var modes, out string error))
            {
                Log.Error($"保存显示拓扑失败：{error}");
                return null;
            }

            _savedPaths = paths;
            _savedModes = modes;

            var vdd = VirtualScreen.VirtualDeviceName;
            foreach (var d in Monitors.Enumerate())
            {
                if (!string.IsNullOrEmpty(exceptDevice) && string.Equals(d.Name, exceptDevice, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(vdd) && string.Equals(d.Name, vdd, StringComparison.OrdinalIgnoreCase)) continue;
                if (LooksVirtual(d.Name)) continue;

                Saved = new SavedDisplay(d.Name, d.Width, d.Height, 0, d.X, d.Y);
                Log.Info($"已保存显示拓扑：{paths.Length} 条 path / {modes.Length} 条 mode，物理屏 {d.Name} {d.Width}×{d.Height}@({d.X},{d.Y})");
                return Saved;
            }

            Log.Info($"已保存显示拓扑：{paths.Length} 条 path / {modes.Length} 条 mode（未找到物理屏）");
            return Saved;
        }
    }

    /// <summary>
    /// 只留一块屏：目标屏成为唯一 active 输出，桌面原点落在 (0,0)，物理屏从拓扑里消失（面板无信号）。
    /// width/height/refreshHz 只用于日志与后续套模式提示，拓扑本身沿用驱动现成模式——自己造的时序
    /// 在 IddCx 上容易被判非法，这也是之前 87 的来源之一。
    /// </summary>
    public static bool SwitchToSingle(string gdiName, int width, int height, int refreshHz, out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            if (!TryQuery(out var paths, out var modes, out string queryError))
            {
                detail = queryError;
                return false;
            }

            int targetIndex = -1;
            int otherActive = -1;
            for (int i = 0; i < paths.Length; i++)
            {
                if ((paths[i].Flags & PathActive) == 0) continue;
                if (string.Equals(GetGdiName(paths[i]), gdiName, StringComparison.OrdinalIgnoreCase))
                {
                    targetIndex = i;
                    continue;
                }

                if (otherActive < 0) otherActive = i;
            }

            if (targetIndex < 0)
            {
                detail = $"拓扑里没有活动的 {gdiName}（活动输出：{DescribeActive(paths)}）";
                return false;
            }

            // O2 无变化短路：目标已是唯一活动输出、没有别的活动 path 时，跳过整表 CCD 提交。
            if (otherActive < 0)
            {
                detail = $"已是单目标拓扑（{gdiName}），跳过 CCD 提交";
                Log.Ok($"显示拓扑：{detail}");
                return true;
            }

            var target = paths[targetIndex];

            // 铁律 3：只留一块屏时它的 source 模式必须落在 (0,0)。
            var patchedModes = (ModeInfo[])modes.Clone();
            int patched = 0;
            for (int i = 0; i < patchedModes.Length; i++)
            {
                if (patchedModes[i].InfoType != ModeSource) continue;
                if (patchedModes[i].AdapterId.LowPart != target.Source.AdapterId.LowPart) continue;
                if (patchedModes[i].AdapterId.HighPart != target.Source.AdapterId.HighPart) continue;
                if (patchedModes[i].Id != target.Source.Id) continue;

                patchedModes[i].Source.PositionX = 0;
                patchedModes[i].Source.PositionY = 0;
                patched++;
            }

            if (patched == 0) Log.Warn($"虚拟屏 {gdiName} 没有对应的源模式条目，位置可能不在原点");

            // 三种提交形态：整表（保留非活动 path）/ 单条 / 两条。实测整表就够，另两种是救命备份。
            var formFull = (PathInfo[])paths.Clone();
            for (int i = 0; i < formFull.Length; i++)
            {
                if (i == targetIndex) continue;
                formFull[i].Flags &= ~PathActive;
            }

            var formTwo = new List<PathInfo> { target };
            if (otherActive >= 0)
            {
                var phys = paths[otherActive];
                phys.Flags &= ~PathActive;
                formTwo.Add(phys);
            }

            var forms = new (string Name, PathInfo[] Paths)[]
            {
                ("整表", formFull),
                ("单条", new[] { target }),
                ("两条", formTwo.ToArray()),
            };

            foreach (var (name, formPaths) in forms)
            {
                foreach (uint flags in FlagSets)
                {
                    int rc = SetDisplayConfig((uint)formPaths.Length, formPaths, (uint)patchedModes.Length, patchedModes, flags);
                    if (rc == 0)
                    {
                        detail = $"{name}形态提交成功（flags 0x{flags:X}，{width}×{height}@{refreshHz} 为目标，源模式补正 {patched} 条）";
                        Log.Ok($"显示拓扑已切换：只留 {gdiName}，{detail}");
                        return true;
                    }

                    Log.Warn($"SetDisplayConfig {name}形态失败 rc={rc}（flags 0x{flags:X}）");
                }
            }

            // 全失败：原样回灌，绝不把机器留在半残状态
            RestorePhysical(out _);
            detail = "三种提交形态都被系统拒绝，已回灌原拓扑";
            return false;
        }
    }

    /// <summary>把进入前保存的拓扑原样恢复（物理屏重新点亮）。</summary>
    public static bool RestorePhysical(out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            if (_savedPaths == null || _savedModes == null)
            {
                detail = "没有保存过拓扑，跳过恢复";
                return false;
            }

            foreach (uint flags in FlagSets)
            {
                int rc = SetDisplayConfig((uint)_savedPaths.Length, _savedPaths, (uint)_savedModes.Length, _savedModes, flags);
                if (rc == 0)
                {
                    detail = $"已恢复原拓扑（活动输出：{DescribeActive(_savedPaths)}）";
                    Log.Ok(detail);
                    return true;
                }

                Log.Warn($"恢复原拓扑失败 rc={rc}（flags 0x{flags:X}）");
            }

            if (ExtendAll())
            {
                detail = "原拓扑恢复被拒，已改用扩展模式把屏都挂回来";
                Log.Warn(detail);
                return true;
            }

            detail = "恢复原拓扑失败";
            Log.Error(detail);
            return false;
        }
    }

    /// <summary>把所有显示输出扩展开（虚拟屏没挂到桌面时的补救）。</summary>
    /// <summary>
    /// 把指定的虚拟屏从桌面拓扑里摘掉，其它输出（所有物理屏）原样保留。
    /// 和 ChangeDisplaySettingsEx(dev, NULL) 的区别：那个只改注册表、当前会话不生效（实测 rc=0 但屏还挂着），
    /// 真正让桌面变回去必须走 CCD 提交整表。
    /// </summary>
    public static bool DetachVirtual(string gdiName, out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            if (string.IsNullOrEmpty(gdiName))
            {
                detail = "没有可摘的虚拟屏设备名";
                return false;
            }

            if (!TryQuery(out var paths, out var modes, out string queryError))
            {
                detail = queryError;
                return false;
            }

            int removed = 0;
            int keptActive = 0;
            var form = (PathInfo[])paths.Clone();
            for (int i = 0; i < form.Length; i++)
            {
                if ((form[i].Flags & PathActive) == 0) continue;
                if (!string.Equals(GetGdiName(form[i]), gdiName, StringComparison.OrdinalIgnoreCase)) continue;

                form[i].Flags &= ~PathActive;
                removed++;
            }

            for (int i = 0; i < form.Length; i++)
            {
                if ((form[i].Flags & PathActive) == 0) continue;
                keptActive++;
            }

            if (removed == 0)
            {
                detail = $"拓扑里没有活动的 {gdiName}（活动输出：{DescribeActive(paths)}）";
                return false;
            }

            if (keptActive == 0)
            {
                detail = $"摘掉 {gdiName} 会让桌面一块屏都不剩，已放弃";
                Log.Warn(detail);
                return false;
            }

            // 摘掉虚拟屏后剩下的屏要落在原点，否则桌面会挂在偏移位置上（表现为"墙纸只显示一角"）。
            var patchedModes = (ModeInfo[])modes.Clone();
            int patched = 0;
            for (int i = 0; i < form.Length; i++)
            {
                if ((form[i].Flags & PathActive) == 0) continue;
                for (int m = 0; m < patchedModes.Length; m++)
                {
                    if (patchedModes[m].InfoType != ModeSource) continue;
                    if (patchedModes[m].AdapterId.LowPart != form[i].Source.AdapterId.LowPart) continue;
                    if (patchedModes[m].AdapterId.HighPart != form[i].Source.AdapterId.HighPart) continue;
                    if (patchedModes[m].Id != form[i].Source.Id) continue;

                    patchedModes[m].Source.PositionX = 0;
                    patchedModes[m].Source.PositionY = 0;
                    patched++;
                }
            }

            foreach (uint flags in FlagSets)
            {
                int rc = SetDisplayConfig((uint)form.Length, form, (uint)patchedModes.Length, patchedModes, flags);
                if (rc == 0)
                {
                    detail = $"已把虚拟屏 {gdiName} 摘出桌面（{removed} 条活动 path，剩 {keptActive} 块屏，源位置补正 {patched} 条，flags 0x{flags:X}）";
                    Log.Ok(detail);
                    return true;
                }

                Log.Warn($"摘虚拟屏 {gdiName} 失败 rc={rc}（flags 0x{flags:X}）");
            }

            detail = $"摘虚拟屏 {gdiName} 的四种提交形态都被系统拒绝";
            Log.Warn(detail);
            return false;
        }
    }

    /// <summary>
    /// 显式把一条当前不在桌面拓扑里的输出激活（supplied-config 形态）。
    /// 与 ExtendAll 的区别：ExtendAll 走 SDC_TOPOLOGY_EXTEND 预设，只对"系统认为可扩展"的输出生效；
    /// 虚拟屏被摘出桌面后往往不在这个集合里，只能把目标 path 的 ACTIVE 位自己翻过来再整份提交。
    /// 失败不改动现状（SetDisplayConfig 被拒 = 什么都没变）。
    /// </summary>
    public static bool ActivateVirtual(string gdiName, int width, int height, out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            if (!TryQuery(out var paths, out var modes, out string queryError))
            {
                detail = queryError;
                return false;
            }

            int index = -1;
            for (int i = 0; i < paths.Length; i++)
            {
                if (string.Equals(GetGdiName(paths[i]), gdiName, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                detail = $"拓扑里没有 {gdiName} 这条 path（活动输出：{DescribeActive(paths)}）";
                return false;
            }

            if ((paths[index].Flags & PathActive) != 0)
            {
                detail = $"{gdiName} 已经是活动输出";
                return true;
            }

            var target = paths[index];
            var patchedModes = (ModeInfo[])modes.Clone();
            int patched = 0;
            int right = RightEdge(paths, modes);

            for (int i = 0; i < patchedModes.Length; i++)
            {
                if (patchedModes[i].InfoType != ModeSource) continue;
                if (patchedModes[i].AdapterId.LowPart != target.Source.AdapterId.LowPart) continue;
                if (patchedModes[i].AdapterId.HighPart != target.Source.AdapterId.HighPart) continue;
                if (patchedModes[i].Id != target.Source.Id) continue;

                // 扩展位必须摆在现有桌面右边界之外：和主屏重叠在 CCD 里等于克隆，必被拒。
                if (patchedModes[i].Source.PositionX < right) patchedModes[i].Source.PositionX = right;
                if (patchedModes[i].Source.PositionY != 0) patchedModes[i].Source.PositionY = 0;
                patched++;
            }

            if (patched == 0) Log.Warn($"{gdiName} 没有可用的源模式条目，走合成兜底");

            var form = (PathInfo[])paths.Clone();
            form[index].Flags |= PathActive;

            uint synthIdx = uint.MaxValue;
            if (patched == 0)
            {
                // 2026-12-12 真机：被摘出桌面的 DISPLAY123 在 QDC_ALL_PATHS 结果里一条源模式都没有
                // （整表只有 3 条 mode，全是活着的物理屏的），照旧逻辑只能报"没有可用的源模式条目"。
                // 这里自己合成一条源模式补进数组：Id 沿用 path 引用的那个 Id（SetDisplayConfig 按 Id 认），
                // 位置摆到现有桌面右边界之外（重叠＝克隆，必被拒）。
                var synth = default(ModeInfo);
                synth.InfoType = ModeSource;
                synth.Id = target.Source.Id;
                synth.AdapterId = target.Source.AdapterId;
                synth.Source.Width = (uint)(width > 0 ? width : 1920);
                synth.Source.Height = (uint)(height > 0 ? height : 1080);
                synth.Source.PixelFormat = 32; // DISPLAYCONFIG_PIXELFORMAT_32BPP
                synth.Source.PositionX = right;
                synth.Source.PositionY = 0;

                Array.Resize(ref patchedModes, patchedModes.Length + 1);
                patchedModes[^1] = synth;
                synthIdx = (uint)(patchedModes.Length - 1);
                form[index].Source.ModeInfoIdx = synthIdx;
                patched = 1;
                Log.Warn($"{gdiName} 没有可用的源模式条目，已合成 1 条 {synth.Source.Width}×{synth.Source.Height}@({right},0)");
            }

            foreach (uint flags in FlagSets)
            {
                int rc = SetDisplayConfig((uint)form.Length, form, (uint)patchedModes.Length, patchedModes, flags);
                if (rc == 0)
                {
                    detail = $"{gdiName} 已挂回桌面（flags 0x{flags:X}，"
                             + (synthIdx == uint.MaxValue ? $"源位置补正 {patched} 条" : $"合成源模式 idx={synthIdx}")
                             + $"，右边界 {right}）";
                    Log.Ok(detail);
                    return true;
                }

                Log.Warn($"激活 {gdiName} 失败 rc={rc}（flags 0x{flags:X}）");
            }

            detail = $"激活 {gdiName} 的四种提交形态都被系统拒绝";
            return false;
        }
    }

    /// <summary>现有活动桌面的右边界（像素），给扩展位定位用。</summary>
    private static int RightEdge(PathInfo[] paths, ModeInfo[] modes)
    {
        int right = 0;
        foreach (var p in paths)
        {
            if ((p.Flags & PathActive) == 0) continue;
            foreach (var m in modes)
            {
                if (m.InfoType != ModeSource) continue;
                if (m.AdapterId.LowPart != p.Source.AdapterId.LowPart) continue;
                if (m.AdapterId.HighPart != p.Source.AdapterId.HighPart) continue;
                if (m.Id != p.Source.Id) continue;
                int edge = m.Source.PositionX + (int)m.Source.Width;
                if (edge > right) right = edge;
            }
        }

        return right;
    }

    public static bool ExtendAll()
    {
        // 2026-12-12 真机修正：原来只传 SDC_TOPOLOGY_EXTEND|SDC_APPLY(0x84)，缺 SDC_VIRTUAL_MODE_AWARE(0x8000)，
        // 在这台机器上每次都被 ERROR_INVALID_PARAMETER(87) 拒（日志"MENGYAN 扩展开所有显示输出 rc=87"出现过 3 次），
        // 于是虚拟屏一旦被摘出桌面（服务退出兜底/关屏退出都会摘）就再也挂不回来：
        // 关闭屏幕与非原生分辨率的虚拟屏分支全部退化成"这台机器上没有虚拟显示器"。
        // 按本文件顶部铁律 1，提交必须带 0x8000。这里给三档递进，日志记下真正过的那一档。
        uint[] sets =
        {
            SDC_TOPOLOGY_EXTEND | SDC_APPLY | SDC_VIRTUAL_MODE_AWARE,
            SDC_TOPOLOGY_EXTEND | SDC_APPLY | SDC_VIRTUAL_MODE_AWARE | SDC_ALLOW_CHANGES,
            SDC_TOPOLOGY_EXTEND | SDC_APPLY | SDC_VIRTUAL_MODE_AWARE | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES,
        };

        foreach (uint flags in sets)
        {
            int rc = SetDisplayConfig(0, Array.Empty<PathInfo>(), 0, Array.Empty<ModeInfo>(), flags);
            if (rc == 0)
            {
                Log.Info($"扩展开所有显示输出 rc=0（flags 0x{flags:X}）");
                return true;
            }

            Log.Warn($"扩展开显示输出失败 rc={rc}（flags 0x{flags:X}）");
        }

        return false;
    }

    private static bool TryQuery(out PathInfo[] paths, out ModeInfo[] modes, out string error)
    {
        paths = Array.Empty<PathInfo>();
        modes = Array.Empty<ModeInfo>();
        error = string.Empty;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int rc = GetDisplayConfigBufferSizes(QDC_ALL_PATHS | QDC_VIRTUAL_MODE_AWARE, out uint numPaths, out uint numModes);
            if (rc != 0)
            {
                error = $"GetDisplayConfigBufferSizes 失败 rc={rc}";
                return false;
            }

            var pathBuf = new PathInfo[Math.Max(1, numPaths)];
            var modeBuf = new ModeInfo[Math.Max(1, numModes)];
            uint pCount = (uint)pathBuf.Length;
            uint mCount = (uint)modeBuf.Length;

            rc = QueryDisplayConfig(QDC_ALL_PATHS | QDC_VIRTUAL_MODE_AWARE, ref pCount, pathBuf, ref mCount, modeBuf, IntPtr.Zero);
            if (rc == 0)
            {
                Array.Resize(ref pathBuf, (int)pCount);
                Array.Resize(ref modeBuf, (int)mCount);
                paths = pathBuf;
                modes = modeBuf;
                return true;
            }

            error = $"QueryDisplayConfig 失败 rc={rc}";
            Thread.Sleep(120);
        }

        return false;
    }

    private static string GetGdiName(PathInfo path)
    {
        var name = new SourceDeviceName
        {
            Type = 1, // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
            Size = (uint)Marshal.SizeOf<SourceDeviceName>(),
            AdapterId = path.Source.AdapterId,
            Id = path.Source.Id,
            GdiDeviceName = string.Empty,
        };

        return DisplayConfigGetDeviceInfo(ref name) == 0 ? name.GdiDeviceName : string.Empty;
    }

    private static string DescribeActive(PathInfo[] paths)
    {
        var names = new List<string>();
        foreach (var p in paths)
        {
            if ((p.Flags & PathActive) == 0) continue;
            string n = GetGdiName(p);
            if (!string.IsNullOrEmpty(n)) names.Add(n);
        }

        return names.Count == 0 ? "无" : string.Join("、", names);
    }

    private static bool LooksVirtual(string deviceName)
    {
        var vdd = VirtualScreen.VirtualDeviceName;
        if (!string.IsNullOrEmpty(vdd) && string.Equals(deviceName, vdd, StringComparison.OrdinalIgnoreCase)) return true;

        return deviceName.Contains("DISPLAY8", StringComparison.OrdinalIgnoreCase);
    }
}