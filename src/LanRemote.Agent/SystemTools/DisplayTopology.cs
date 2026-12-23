using System.Runtime.InteropServices;
using LanRemote.Agent.Capture;
using LanRemote.Shared;
using LanRemote.Shared.Video;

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
    private const uint ModeTarget = 2;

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDeviceName
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string AdapterDevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevModeW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_SET_PRIMARY = 0x00000004;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int ENUM_REGISTRY_SETTINGS = -2;
    private const uint DM_POSITION = 0x00000020;
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray,
        ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint numPathArrayElements, [In] PathInfo[] pathArray,
        uint numModeInfoArrayElements, [In] ModeInfo[] modeInfoArray, uint flags);

    /// <summary>
    /// 同一入口的裸指针签名。2026-12-21 定案：用 <c>SDC_TOPOLOGY_*</c> 让系统自己造拓扑时，
    /// 两个数组长度必须是 0 且**指针必须是 NULL**；传 <c>Array.Empty&lt;T&gt;()</c> 让封送器
    /// 给一个非空指针（哪怕长度 0）就会被判 ERROR_INVALID_PARAMETER(87)。
    /// 证据：同一台 MENGYAN、同一身份 23108、同一秒级窗口内，
    /// 探针脚本 SetDisplayConfig(0, NULL, 0, NULL, 0x8084) rc=0，
    /// 而本文件 ExtendAll 用空数组调用三轮全 87。
    /// </summary>
    [DllImport("user32.dll", EntryPoint = "SetDisplayConfig")]
    private static extern int SetDisplayConfigRaw(uint numPathArrayElements, IntPtr pathArray,
        uint numModeInfoArrayElements, IntPtr modeInfoArray, uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName deviceName);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfoAdapter(ref AdapterDeviceName deviceName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DevModeW devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string deviceName, ref DevModeW devMode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string deviceName, IntPtr devMode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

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
                // 用户机常驻多个虚拟显示适配器（GameViewer/Oray/MuMu/VDD…）。
                // 以前只按 DISPLAY8 名字猜，会把当时占着桌面的第三方虚拟屏（如 GameViewer
                // \\.\DISPLAY25）当成物理屏存下来；退出时把拓扑恢复成那块虚拟屏，真实物理屏反而一直黑。
                if (d.Virtual || LooksVirtual(d.Name)) continue;

                Saved = new SavedDisplay(d.Name, d.Width, d.Height, d.Hz, d.X, d.Y);
                Log.Info($"已保存显示拓扑：{paths.Length} 条 path / {modes.Length} 条 mode，物理屏 {d.Name} {d.Width}×{d.Height}@{d.Hz}@({d.X},{d.Y})");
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
        if (CcdSessionBridge.TryProxy($"SWITCH|{gdiName}|{width}|{height}|{refreshHz}", out bool proxied, out string proxiedDetail))
        {
            detail = proxiedDetail + "（登录会话代理）";
            return proxied;
        }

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
                uint[] plan = PlanSubmit(formPaths, patchedModes, $"只留一块屏（{name}形态）");
                foreach (uint flags in plan)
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
        if (CcdSessionBridge.TryProxy("RESTORE", out bool proxied, out string proxiedDetail))
        {
            detail = proxiedDetail + "（登录会话代理）";
            return proxied;
        }

        lock (Gate)
        {
            detail = string.Empty;
            if (_savedPaths == null || _savedModes == null)
            {
                detail = "没有保存过拓扑";
                return EnsurePhysicalActive(out detail);
            }

            // 保存快照本身若只有虚拟屏（例如上一轮异常后第三方虚拟屏占着桌面），
            // 原样回灌只会继续黑掉物理屏，直接走物理屏兜底。
            if (!HasActivePhysical(_savedPaths))
            {
                Log.Warn("保存的拓扑里没有活动物理屏，改用物理屏兜底恢复");
                return EnsurePhysicalActive(out detail);
            }

            uint[] restorePlan = PlanSubmit(_savedPaths, _savedModes, "恢复原拓扑");
            foreach (uint flags in restorePlan)
            {
                int rc = SetDisplayConfig((uint)_savedPaths.Length, _savedPaths, (uint)_savedModes.Length, _savedModes, flags);
                if (rc == 0)
                {
                    if (EnsurePhysicalActive(out string ensured))
                    {
                        detail = $"已恢复原拓扑（活动输出：{DescribeActive(_savedPaths)}）";
                        if (!string.IsNullOrEmpty(ensured)) detail += "；" + ensured;
                        Log.Ok(detail);
                        return true;
                    }

                    detail = "原拓扑回灌成功但没有物理屏活动";
                    Log.Warn(detail);
                    return false;
                }

                Log.Warn($"恢复原拓扑失败 rc={rc}（flags 0x{flags:X}）");
            }

            if (ExtendAll() && EnsurePhysicalActive(out string extendEnsured))
            {
                detail = "原拓扑恢复被拒，已改用扩展模式把屏都挂回来";
                Log.Warn(detail);
                return true;
            }

            if (EnsurePhysicalActive(out string fallback))
            {
                detail = "原拓扑回灌失败，已按物理屏兜底恢复：" + fallback;
                Log.Warn(detail);
                return true;
            }

            detail = "恢复原拓扑失败：" + fallback;
            Log.Error(detail);
            return false;
        }
    }

    /// <summary>
    /// 物理屏兜底恢复：把桌面上的虚拟输出摘掉，再按真实 PCI 显卡输出把物理屏重新点亮。
    /// 触发场景：Windows 重启显示驱动后 \\.\DISPLAYn 重编号、保存的 CCD 快照失效，
    /// 或上一轮把第三方虚拟屏当成了物理屏。此路径只认 adapter 设备路径里的 PCI 段，
    /// 不靠 DISPLAY 编号和适配器名字猜，避免再次把虚拟屏写进拓扑。
    /// </summary>
    public static bool EnsurePhysicalActive(out string detail)
    {
        if (CcdSessionBridge.TryProxy("ENSURE", out bool proxied, out string proxiedDetail))
        {
            detail = proxiedDetail + "（登录会话代理）";
            return proxied;
        }

        lock (Gate)
        {
            detail = string.Empty;
            try
            {
                if (TryQuery(QDC_ONLY_ACTIVE_PATHS | QDC_VIRTUAL_MODE_AWARE, out var activePaths, out _, out string qerr))
                {
                    var activePhysical = new List<PathInfo>();
                    var activeVirtual = new List<PathInfo>();
                    foreach (var p in activePaths)
                    {
                        if ((p.Flags & PathActive) == 0) continue;
                        if (IsPhysicalPath(p)) activePhysical.Add(p);
                        else activeVirtual.Add(p);
                    }

                    if (activePhysical.Count > 0)
                    {
                        // 已经有物理屏在桌面：把残留的活动虚拟输出摘掉，保证退出后只剩物理屏。
                        foreach (var vp in activeVirtual)
                        {
                            string vgdi = GetGdiName(vp);
                            if (string.IsNullOrEmpty(vgdi)) continue;
                            if (DetachVirtual(vgdi, out _)) continue;
                            int rc = ChangeDisplaySettingsExW(vgdi, IntPtr.Zero, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
                            Log.Info($"退出兜底摘虚拟输出 {vgdi} rc={rc}");
                        }

                        detail = $"物理屏活动（{activePhysical.Count} 条 path）";
                        return true;
                    }
                }

                // 当前桌面没有物理屏：先摘掉活动虚拟输出，再重新枚举物理路径（重编号后拿新名字）。
                if (TryQuery(QDC_ONLY_ACTIVE_PATHS | QDC_VIRTUAL_MODE_AWARE, out var onlyVirtual, out _, out _))
                {
                    foreach (var vp in onlyVirtual)
                    {
                        if ((vp.Flags & PathActive) == 0 || IsPhysicalPath(vp)) continue;
                        string vgdi = GetGdiName(vp);
                        if (string.IsNullOrEmpty(vgdi)) continue;
                        int rc = ChangeDisplaySettingsExW(vgdi, IntPtr.Zero, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
                        Log.Info($"兜底摘活动虚拟输出 {vgdi} rc={rc}");
                    }
                }

                Thread.Sleep(250);

                var candidates = new List<string>();
                if (TryQuery(QDC_ALL_PATHS | QDC_VIRTUAL_MODE_AWARE, out var allPaths, out _, out _))
                {
                    foreach (var p in allPaths)
                    {
                        if (p.Target.TargetAvailable == 0) continue;
                        if (!IsPhysicalPath(p)) continue;
                        string gdi = GetGdiName(p);
                        if (!string.IsNullOrEmpty(gdi) && !candidates.Contains(gdi, StringComparer.OrdinalIgnoreCase))
                        {
                            candidates.Add(gdi);
                        }
                    }
                }

                // 补上枚举到的物理设备（某些驱动 targetAvailable 标志不稳定，但模式表可读）。
                foreach (var d in DisplayDevices.Enumerate(includeDetached: true))
                {
                    if (d.Virtual || d.Adapter.Contains("Basic", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!candidates.Contains(d.DeviceName, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(d.DeviceName);
                    }
                }

                // 2026-12-18 实机：VDD 的模式表会挂到物理屏的 \\.\DISPLAYn 上，枚举出 2560×1600@240，
                // 而物理面板根本没有 240 档 → ChangeDisplaySettingsEx 统统被拒，
                // 自愈就误判成"点不亮物理屏"，最后只能靠 DisplaySwitch /internal 兜底。
                // 所以一个设备要按 Hz 分档多试几轮，不能一次没成就放弃。
                foreach (string dev in candidates)
                {
                    string lastDesc = "无可用模式";
                    for (int pass = 0; pass < 3; pass++)
                    {
                        if (TryActivatePhysical(dev, pass, out long area, out string modeDesc))
                        {
                            Thread.Sleep(350);
                            if (GetSystemMetrics(0) > 0 && HasActivePhysical(null))
                            {
                                detail = $"已用物理屏兜底点亮：{dev} {modeDesc}（分档 pass={pass}）";
                                Log.Ok(detail);
                                return true;
                            }
                        }

                        lastDesc = modeDesc;
                        if (pass == 0 && modeDesc.Contains('@'))
                        {
                            // 第一档（60Hz）就失败，说明这个尺寸没 60 档，继续往低档/任意档试
                        }
                    }

                    Log.Warn($"物理屏兜底尝试 {dev} {lastDesc} 未生效（已试 60Hz/最低/任意三档）");
                }

                detail = "未找到可点亮的物理屏输出";
                Log.Error(detail);
                return false;
            }
            catch (Exception ex)
            {
                detail = "物理屏兜底恢复异常：" + ex.Message;
                Log.Error(detail);
                return false;
            }
        }
    }

    private static bool HasActivePhysical(PathInfo[]? paths)
    {
        if (paths == null)
        {
            if (!TryQuery(QDC_ONLY_ACTIVE_PATHS | QDC_VIRTUAL_MODE_AWARE, out var active, out _, out _)) return false;
            paths = active;
        }

        foreach (var p in paths)
        {
            if ((p.Flags & PathActive) == 0) continue;
            if (IsPhysicalPath(p)) return true;
        }

        return false;
    }

    private static bool IsPhysicalPath(PathInfo p)
    {
        string adapter = GetAdapterPath(p.Source.AdapterId);
        return adapter.Contains("PCI", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetAdapterPath(Luid adapterId)
    {
        var info = new AdapterDeviceName
        {
            Type = 4, // DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME
            Size = (uint)Marshal.SizeOf<AdapterDeviceName>(),
            AdapterId = adapterId,
            AdapterDevicePath = string.Empty,
        };
        return DisplayConfigGetDeviceInfoAdapter(ref info) == 0 ? info.AdapterDevicePath : string.Empty;
    }

    /// <param name="hzPass">Hz 分档：0=优先 60Hz（面板真实档位）、1=优先最低 ≥48Hz、2=任意（旧行为）。</param>
    private static bool TryActivatePhysical(string deviceName, int hzPass, out long area, out string modeDesc)
    {
        area = 0;
        modeDesc = "无可用模式";
        DevModeW best = default;
        bool hasBest = false;
        long bestArea = 0;
        int bestScore = int.MaxValue;
        int wantW = Saved?.Width ?? 0;
        int wantH = Saved?.Height ?? 0;
        // 没有历史记录时不再默认 240：60Hz 才是绝大多数面板的真实档位，
        // 拿 240 当目标会优先挑到虚拟屏塞进物理屏模式表的那一档（必被拒）。
        int wantHz = Saved != null && Saved.RefreshHz > 0 ? Saved.RefreshHz : 60;
        // pass=1 是"最低档"：把目标 Hz 压到 48，打分就会优先挑最小的可行档位。
        if (hzPass == 1) wantHz = 48;

        for (int i = 0; i < 2048; i++)
        {
            var m = new DevModeW { dmSize = (ushort)Marshal.SizeOf<DevModeW>() };
            if (!EnumDisplaySettingsW(deviceName, i, ref m)) break;
            if (m.dmPelsWidth < 640 || m.dmPelsHeight < 400 || m.dmDisplayFrequency is <= 0 or >= 1000) continue;

            // 同一尺寸会枚举出很多 Hz 档（含 VDD 塞进来的 144/240）。按分档先筛掉不可行的档位，
            // 否则 best 会落在物理面板根本没有的那一档上，ChangeDisplaySettingsEx 一律返回非 0。
            int hz = (int)m.dmDisplayFrequency;
            if (hzPass == 0 && (hz < 58 || hz > 62)) continue;
            if (hzPass == 1 && hz < 48) continue;

            long a = (long)m.dmPelsWidth * m.dmPelsHeight;
            bool better;
            if (wantW > 0 && wantH > 0)
            {
                // 优先匹配进入虚拟屏前那块物理屏的分辨率；找不到再退到最大分辨率。
                bool exact = m.dmPelsWidth == wantW && m.dmPelsHeight == wantH;
                int score = exact
                    ? Math.Abs((int)m.dmDisplayFrequency - wantHz)
                    : 100000 + Math.Abs((int)m.dmPelsWidth - wantW) + Math.Abs((int)m.dmPelsHeight - wantH);
                better = !hasBest || score < bestScore || (score == bestScore && a > bestArea);
                if (better)
                {
                    bestScore = score;
                    bestArea = a;
                    best = m;
                    hasBest = true;
                }
            }
            else
            {
                // 没有历史记录时取最大分辨率；同分辨率取更接近常见高刷的档位。
                int hzDelta = Math.Abs((int)m.dmDisplayFrequency - wantHz);
                better = !hasBest || a > bestArea || (a == bestArea && hzDelta < bestScore);
                if (better)
                {
                    bestScore = hzDelta;
                    bestArea = a;
                    best = m;
                    hasBest = true;
                }
            }
        }

        if (!hasBest) return false;
        area = bestArea;
        modeDesc = $"{best.dmPelsWidth}×{best.dmPelsHeight}@{best.dmDisplayFrequency}";
        best.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        best.dmPositionX = 0;
        best.dmPositionY = 0;
        int rc = ChangeDisplaySettingsExW(deviceName, ref best, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
        return rc == 0;
    }

    /// <summary>把所有显示输出扩展开（虚拟屏没挂到桌面时的补救）。</summary>
    /// <summary>
    /// 把指定的虚拟屏从桌面拓扑里摘掉，其它输出（所有物理屏）原样保留。
    /// 和 ChangeDisplaySettingsEx(dev, NULL) 的区别：那个只改注册表、当前会话不生效（实测 rc=0 但屏还挂着），
    /// 真正让桌面变回去必须走 CCD 提交整表。
    /// </summary>
    public static bool DetachVirtual(string gdiName, out string detail)
    {
        if (CcdSessionBridge.TryProxy($"DETACH|{gdiName}", out bool proxied, out string proxiedDetail))
        {
            detail = proxiedDetail + "（登录会话代理）";
            return proxied;
        }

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

            uint[] detachPlan = PlanSubmit(form, patchedModes, $"摘虚拟屏 {gdiName}");
            foreach (uint flags in detachPlan)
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
        if (CcdSessionBridge.TryProxy($"ACTIVATE|{gdiName}|{width}|{height}", out bool proxied, out string proxiedDetail))
        {
            detail = proxiedDetail + "（登录会话代理）";
            return proxied;
        }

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

            uint[] activatePlan = PlanSubmit(form, patchedModes, $"激活 {gdiName}");
            foreach (uint flags in activatePlan)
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
        if (CcdSessionBridge.TryProxy("EXTEND", out bool proxied, out string proxiedDetail))
        {
            if (proxied) Log.Info($"[CCD] 扩展开全部显示输出成功（登录会话代理）：{proxiedDetail}");
            else Log.Warn($"[CCD] 扩展开全部显示输出失败（登录会话代理）：{proxiedDetail}");
            return proxied;
        }

        return ExtendAllLocal(out _);
    }

    /// <summary>
    /// 本地（调用者身份）扩展开所有显示输出，并把每一档的 rc 带回 <paramref name="detail"/>，
    /// 代理执行失败时日志里能直接看到到底哪一档被拒、rc 是多少。
    /// </summary>
    public static bool ExtendAllLocal(out string detail)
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

        var tried = new List<string>();
        foreach (uint flags in sets)
        {
            // 裸指针 + NULL：让系统自己造拓扑时两个数组必须为 NULL（传空数组会被判 87）。
            int rc = SetDisplayConfigRaw(0, IntPtr.Zero, 0, IntPtr.Zero, flags);
            if (rc == 0)
            {
                detail = $"flags 0x{flags:X} rc=0";
                Log.Info($"扩展开所有显示输出 rc=0（flags 0x{flags:X}）");
                return true;
            }

            tried.Add($"0x{flags:X}→{rc}");
            Log.Warn($"扩展开显示输出失败 rc={rc}（flags 0x{flags:X}）");
        }

        detail = "扩展开全部显示输出被拒 rc=" + string.Join("/", tried);
        return false;
    }

    /// <summary>
    /// 按"整表里有没有坏条目"排好本次提交档位（判据在 <see cref="DisplaySubmitPolicy"/>）。
    /// 有"目标可用但模式索引无效"的 path 时剔掉带 SDC_SAVE_TO_DATABASE 的档位：
    /// 2026-12-21 现场定案——把这些条目写进显示数据库，会让整台机器的 CCD 进入
    /// "任何 SetDisplayConfig 都 87"的退化态（连空路径的 SDC_TOPOLOGY_EXTEND 都被拒）。
    /// </summary>
    private static uint[] PlanSubmit(PathInfo[] paths, ModeInfo[] modes, string label)
    {
        int modeLess = CountModeLessAvailable(paths, modes);
        uint[] plan = DisplaySubmitPolicy.PlanFlags(FlagSets, modeLess, SDC_SAVE_TO_DATABASE, out string note);
        if (note.Length > 0) Log.Warn($"[CCD] {label}：{note}");
        return plan;
    }

    /// <summary>整表里"目标可用、但源/目标模式索引指不到真实 mode 条目"的 path 条数。</summary>
    private static int CountModeLessAvailable(PathInfo[] paths, ModeInfo[] modes)
    {
        var states = new List<DisplaySubmitPolicy.PathModeState>(paths.Length);
        foreach (var p in paths)
        {
            states.Add(new DisplaySubmitPolicy.PathModeState(
                p.Target.TargetAvailable == 1,
                IsModeRefValid(modes, p.Source.ModeInfoIdx, ModeSource, p.Source.AdapterId, p.Source.Id),
                IsModeRefValid(modes, p.Target.ModeInfoIdx, ModeTarget, p.Target.AdapterId, p.Target.Id)));
        }

        return DisplaySubmitPolicy.CountModeLessAvailable(states);
    }

    /// <summary>模式索引是否真的指向本适配器/本端的一条 mode 条目（0xFFFFFFFF、越界、错端都算无效）。</summary>
    private static bool IsModeRefValid(ModeInfo[] modes, uint idx, uint infoType, Luid adapter, uint id)
    {
        if (idx == uint.MaxValue || idx >= (uint)modes.Length) return false;
        var m = modes[idx];
        return m.InfoType == infoType && m.Id == id
               && m.AdapterId.LowPart == adapter.LowPart && m.AdapterId.HighPart == adapter.HighPart;
    }

    private static bool TryQuery(out PathInfo[] paths, out ModeInfo[] modes, out string error)
    {
        return TryQuery(QDC_ALL_PATHS | QDC_VIRTUAL_MODE_AWARE, out paths, out modes, out error);    }

    private static bool TryQuery(uint queryFlags, out PathInfo[] paths, out ModeInfo[] modes, out string error)
    {
        paths = Array.Empty<PathInfo>();
        modes = Array.Empty<ModeInfo>();
        error = string.Empty;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int rc = GetDisplayConfigBufferSizes(queryFlags, out uint numPaths, out uint numModes);
            if (rc != 0)
            {
                error = $"GetDisplayConfigBufferSizes 失败 rc={rc}";
                return false;
            }

            var pathBuf = new PathInfo[Math.Max(1, numPaths)];
            var modeBuf = new ModeInfo[Math.Max(1, numModes)];
            uint pCount = (uint)pathBuf.Length;
            uint mCount = (uint)modeBuf.Length;

            rc = QueryDisplayConfig(queryFlags, ref pCount, pathBuf, ref mCount, modeBuf, IntPtr.Zero);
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