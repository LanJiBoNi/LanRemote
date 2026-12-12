using System.Runtime.InteropServices;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 增强虚拟屏（对标 UU 远程第三档）：把桌面搬到一块虚拟显示器（IddCx，例如 VDD by MTT），
/// 再把物理输出摘出拓扑。物理屏这一刻真的没有信号（无信号待机），
/// 而抓到的是虚拟屏的合成结果，帧率完全不受熄屏影响。
///
/// 2026-12-11 在 MENGYAN 上实测：
///   Virtual Display Driver 26.12.3 装完即出现 DISPLAY\MTT1337 "Generic Monitor (VDD by MTT)"；
///   1080p 可用模式 60/90/120/144/165/240，ChangeDisplaySettingsEx 切 120Hz 返回 0。
///
/// 安全设计：进入虚拟屏后开一个 25 秒的兜底定时器，期间没有 Confirm() 就自动恢复物理屏，
/// 避免"切完拓扑但抓屏没接上"把用户锁在无显示的机器上。
/// </summary>
public static class VirtualScreen
{
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_SET_PRIMARY = 0x00000010;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int ENUM_REGISTRY_SETTINGS = -2;
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint DM_POSITION = 0x00000020;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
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
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumDisplayDevices(string? device, int index, ref DISPLAY_DEVICE deviceInfo, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int ChangeDisplaySettingsEx(string? deviceName, ref DEVMODE devMode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int ChangeDisplaySettingsEx(string? deviceName, IntPtr devMode, IntPtr hwnd, uint flags, IntPtr param);

    private sealed record Display(string DeviceName, string DeviceString, string DeviceId, bool Attached);

    private static readonly object Gate = new();
    private static readonly List<string> Detached = new();
    private static Timer? _safetyTimer;
    private static bool _active;
    /// <summary>虚拟屏已被出帧确认（Confirm 已调用）：P1-5 之后看门狗不再二次回拉物理屏。</summary>
    private static bool _confirmed;

    /// <summary>是否已经切到虚拟屏模式（物理屏已摘出拓扑）。</summary>
    public static bool Active => _active;

    /// <summary>虚拟屏管线是否已确认稳定出帧（确认后关屏兜底看门狗不再二次重建）。</summary>
    public static bool Confirmed => _confirmed;

    /// <summary>兜底定时器到点（虚拟屏一直没出画面）时触发，交给会话把物理屏点亮并重建管线。</summary>
    public static event Action? SafetyExpired;

    /// <summary>增强档生效时虚拟屏的设备名（例如 \\.\DISPLAY86），抓屏要按这个名字定位，不能靠"主屏序号"。</summary>
    public static string? VirtualDeviceName { get; private set; }

    /// <summary>
    /// 反复摘物理输出：Windows 在"只剩一块 IddCx 虚拟屏"时经常自己把物理屏又挂回来，
    /// 所以要连摘几次，直到枚举里真的没有非虚拟的活动输出为止。
    /// </summary>
    public static int DetachPhysicalStable(out string detail)
    {
        detail = string.Empty;
        int total = 0;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int n = DetachPhysical(out string one);
            total += n;
            detail = one;
            Thread.Sleep(600);

            var all = Enumerate();
            var vdd = FindVirtual(all);
            bool anyPhysical = false;
            foreach (var d in all)
            {
                if (!d.Attached) continue;
                if (vdd != null && string.Equals(d.DeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                anyPhysical = true;
                break;
            }

            if (!anyPhysical)
            {
                detail += $"（第 {attempt + 1} 次后稳定，物理屏全部断开）";
                Log.Ok(detail);
                return total;
            }

            Log.Warn($"物理输出又被系统挂回来了，第 {attempt + 1} 次重摘");
        }

        Log.Warn($"连续摘除仍未稳定：{detail}");
        return total;
    }

    /// <summary>当前机器上有没有可用的虚拟显示器（VDD / MTT 一类 IddCx 虚拟屏）。</summary>
    public static bool HasVirtual()
    {
        try
        {
            return FindVirtual(Enumerate()) != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 切到虚拟屏：虚拟屏设为 0,0 主屏并按需要套模式，然后把所有物理输出摘出拓扑。
    /// 成功返回 true，物理屏此刻无信号；画面由虚拟屏继续输出。
    /// </summary>
    public static bool TryEnter(int width, int height, int fps, out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            if (_active)
            {
                detail = "已经在虚拟屏模式";
                return true;
            }
            _confirmed = false;

            var all = Enumerate();
            var vdd = FindVirtual(all);
            if (vdd == null)
            {
                detail = "这台机器上没有虚拟显示器，先装 Virtual Display Driver";
                return false;
            }

            foreach (var d in all)
            {
                Log.Info($"显示输出：{d.DeviceName} · {d.DeviceString} · 已连接={d.Attached} · {d.DeviceId}");
            }

            // 记下物理屏当前模式，退出时照它恢复
            DisplayTopology.SavePhysical(vdd.DeviceName);

            if (width <= 0 || height <= 0)
            {
                // 不知道要多大就用虚拟屏自己的当前模式：传 0×0 进 SwitchToSingle 会拿不到模式而失败
                var cur = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (EnumDisplaySettings(vdd.DeviceName, ENUM_CURRENT_SETTINGS, ref cur))
                {
                    width = (int)cur.dmPelsWidth;
                    height = (int)cur.dmPelsHeight;
                    Log.Warn($"关闭屏幕没给尺寸，沿用超级屏当前模式 {width}×{height}");
                }
                else
                {
                    width = 1920;
                    height = 1080;
                }
            }

            // 先套分辨率、再切拓扑：此刻虚拟屏还是扩展位，改模式不会闪断整个桌面；
            // 切完它成了唯一一块屏，桌面尺寸就已经是用户要的那个，不会二次重排。
            // 2026-12-12 真机修正：这一步必须排在"挂回桌面"之前——ChangeDisplaySettingsEx 会把该适配器的
            // 源模式登记进 CCD 数据库，摘出桌面的虚拟屏（.DISPLAY123 已连接=False）查回来一条源模式都没有，
            // 后置执行时 ActivateVirtual 只能报"没有可用的源模式条目"；前置后才有条目可补正。
            bool modeApplied = false;
            int appliedW = 0, appliedH = 0;
            if (width > 0 && height > 0)
            {
                ApplyMode(vdd.DeviceName, width, height, fps);
                modeApplied = TryGetCurrentMode(vdd.DeviceName, out appliedW, out appliedH);
            }

            // 虚拟屏必须先挂在桌面上，才谈得上"只留它"。之前执行过 DisplaySwitch /internal
            // 会把虚拟屏整体摘出拓扑，这时 FindVirtual 拿不到活动 path，切换必然失败。
            if (!IsOnDesktop(all, vdd.DeviceName))
            {
                Log.Warn("虚拟屏不在桌面拓扑里，先走系统扩展命令把它挂回桌面");
                // 2026-12-12 真机：SDC_TOPOLOGY_EXTEND 在这台机器上恒被拒（rc=87，带不带 0x8000 都拒），
                // 但系统自带的 DisplaySwitch /extend 能把摘出桌面的 DISPLAY123 挂回来（实测上桌成功）。
                // 它和 CCD 走同一条通道，只是由系统自己拼配置，不会被这套 supplied-config 的校验拒掉。
                // O1：只有真挂上才值得等那 1500ms。
                bool back = ExtendViaDisplaySwitch() && WaitForOnDesktop(vdd.DeviceName, 1500);
                if (!back)
                {
                    back = DisplayTopology.ExtendAll() && WaitForOnDesktop(vdd.DeviceName, 1500);
                }
                if (!back)
                {
                    // 2026-12-12 真机：SDC_TOPOLOGY_EXTEND 在这台机器上被拒（rc=87，带不带 0x8000 都拒），
                    // 摘出桌面后的虚拟屏只能自己翻 ACTIVE 位挂回来。
                    Log.Warn("扩展开没能把虚拟屏挂回桌面，改用显式激活");
                    back = DisplayTopology.ActivateVirtual(vdd.DeviceName, width, height, out string actDetail)
                           && WaitForOnDesktop(vdd.DeviceName, 1500);
                    if (!back) Log.Warn($"显式激活也失败：{actDetail}");
                }

                if (!back)
                {
                    detail = "虚拟显示器没有挂到桌面（扩展与显式激活都失败），先手动在显示设置里启用它";
                    Log.Warn(detail);
                    return false;
                }

                all = Enumerate();
                vdd = FindVirtual(all) ?? vdd;

                // 挂回桌面后系统会给它一个自己的默认模式（实测 2194×1234），这时必须再套一次用户要的那档。
                // 但"挂回"这条分支只有在虚拟屏掉出拓扑时才走；如果挂回后模式没有被系统改掉（还是上面第 216 行
                // 那次套出来的尺寸），就不用白套第二遍——一次 ApplyMode 实测 200–400ms，白套一次就是
                // "切一档多三四百毫秒"。注意只比 ApplyMode 实际落下的尺寸（可能已降级），不能拿请求尺寸比，
                // 否则降级档每次都会被判成"没套上"而再套一次。
                int curW = 0, curH = 0;
                bool unchanged = modeApplied && TryGetCurrentMode(vdd.DeviceName, out curW, out curH)
                                 && curW == appliedW && curH == appliedH;
                if (width > 0 && height > 0 && !unchanged)
                {
                    ApplyMode(vdd.DeviceName, width, height, fps);
                }
            }

            // 关键一步：走 CCD（SetDisplayConfig）一次把"虚拟屏 active + 物理屏 inactive"整份拓扑提交上去。
            // 2026-12-11 的教训：用 ChangeDisplaySettingsEx(dev, null) 逐块摘，Windows 0.6 秒内就挂回来，
            // 连摘 4 次都失败（日志"连续摘除仍未稳定"）。CCD 是原子的，系统不会把 inactive 的 path 再激活。
            bool ok = DisplayTopology.SwitchToSingle(vdd.DeviceName, width, height, fps, out string ccdDetail);
            if (!ok)
            {
                Log.Warn($"切虚拟屏失败（{ccdDetail}），扩展开重挂后重试一次");
                // O1：扩展开失败是同步 rc，只有成功才值得等 1500ms。
                if (!(DisplayTopology.ExtendAll() && WaitForOnDesktop(vdd.DeviceName, 1500))
                    && !IsOnDesktop(all, vdd.DeviceName))
                {
                    DisplayTopology.ActivateVirtual(vdd.DeviceName, width, height, out _);
                    WaitForOnDesktop(vdd.DeviceName, 1500);
                }
                all = Enumerate();
                vdd = FindVirtual(all) ?? vdd;
                ok = DisplayTopology.SwitchToSingle(vdd.DeviceName, width, height, fps, out ccdDetail);
            }

            if (!ok)
            {
                // 切不过去就老实报失败，让上层退回老关屏逻辑——绝不把用户晾在没有画面的状态
                detail = $"显示拓扑切换失败：{ccdDetail}";
                Log.Warn(detail);
                DisplayTopology.RestorePhysical(out _);
                return false;
            }

            // 拓扑变了之后 GDI 设备名可能重新编号，按设备 ID 重新认一次虚拟屏
            var after = Enumerate();
            var vddNow = FindVirtual(after) ?? vdd;
            VirtualDeviceName = vddNow.DeviceName;
            _active = true;
            _safetyTimer?.Dispose();
            _safetyTimer = new Timer(_ =>
            {
                if (!_active) return;
                Log.Warn("虚拟屏模式 25 秒没被确认，自动恢复物理输出（避免把用户锁在没画面的机器上）");
                try { SafetyExpired?.Invoke(); } catch { /* 忽略 */ }
                TryExit(out string _);
            }, null, 25_000, Timeout.Infinite);

            // 回执带"真实生效的模式 + 降级原因"：用户选的档位与驱动实际落下的不一致时，
            // 界面必须能看到"已降级到 X"，而不是以为自己选的那档生效了。
            int aw = 0, ah = 0;
            bool haveActual = TryGetCurrentMode(vddNow.DeviceName, out aw, out ah);
            string actualTxt = haveActual ? $"{aw}×{ah}" : "尺寸未知";
            bool degraded = haveActual && width > 0 && (aw != width || ah != height);
            if (haveActual)
            {
                // 挂回拓扑、提交 CCD 之后系统可能又改过一次模式，所以这里以实测为准重置三项事实：
                // 编码尺寸锁定、回执、[切档] 日志都只读这三项，绝不再各自算一遍。
                LastModeWidth = aw;
                LastModeHeight = ah;
                LastModeDegraded = degraded;
                if (degraded && LastModeNote.Length == 0)
                {
                    LastModeNote = $"已降级到 {aw}×{ah}（请求 {width}×{height}@{fps}，驱动模式表没有该档）";
                }
            }
            string degradeTxt = degraded
                ? $"，{(LastModeNote.Contains($"{aw}×{ah}", StringComparison.Ordinal) ? LastModeNote : $"已降级到 {aw}×{ah}（请求 {width}×{height}@{fps}）")}"
                : string.Empty;

            detail = $"桌面已搬到虚拟屏 {vddNow.DeviceName} {actualTxt}，物理屏已断信号（{ccdDetail}）{degradeTxt}";
            Log.Ok(detail);
            return true;
        }
    }

    /// <summary>
    /// 超级屏已经生效时，只换它的显示模式，不动拓扑（物理屏依旧无信号）。
    /// 这是"改分辨率不卡"的关键：以前改分辨率要重置一次物理屏模式、再提交一次拓扑，
    /// 两次全桌面重建叠在一起，控制端能看到好几秒冻结；现在只有一次模式切换。
    /// </summary>
    public static bool ApplyActiveMode(int width, int height, int fps, out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            if (!_active)
            {
                detail = "当前不在超级屏模式";
                return false;
            }

            string? dev = VirtualDeviceName;
            if (string.IsNullOrEmpty(dev))
            {
                detail = "找不到超级屏设备";
                return false;
            }

            bool ok = ApplyMode(dev, width, height, fps);

            // 回执必须报"真实生效的模式"，而不是"请求的档位"：把驱动实际落下的尺寸读回来，
            // 与请求不一致就把降级原因一起带出去（界面写"已降级到 X"），绝不允许静默。
            int aw = 0, ah = 0;
            bool haveActual = ok && TryGetCurrentMode(dev, out aw, out ah);
            if (!haveActual)
            {
                aw = width;
                ah = height;
            }

            string actualTxt = $"{aw}×{ah}@{fps}";
            bool degraded = aw != width || ah != height;
            if (haveActual)
            {
                // 以"实测落下的模式"为唯一事实源：上层（编码尺寸锁定 / 回执 / 日志）全部读这三项，
                // 不再各自算一遍，避免出现"界面标 A、日志写 B、实际传 C"。
                LastModeWidth = aw;
                LastModeHeight = ah;
                LastModeDegraded = degraded;
            }
            detail = ok
                ? $"超级屏 {dev} 已切到 {actualTxt}"
                  + (degraded && LastModeNote.Length > 0 ? $"，{LastModeNote}" : string.Empty)
                  + (degraded && LastModeNote.Length == 0 ? $"（已降级到 {aw}×{ah}，驱动没有 {width}×{height} 这一档）" : string.Empty)
                : $"超级屏 {dev} 切 {width}×{height}@{fps} 失败";

            if (ok)
            {
                // 换模式会重建桌面，IddCx 设备有时会重新编号，按设备 ID 再认一次
                var vddNow = FindVirtual(Enumerate());
                if (vddNow != null) VirtualDeviceName = vddNow.DeviceName;
            }

            Log.Info(detail);
            return ok;
        }
    }

    /// <summary>虚拟屏当前模式（拿不到就返回 0×0），给"关闭屏幕时不知道该用多大"兜底。</summary>
    public static (int Width, int Height) CurrentMode()
    {
        try
        {
            var vdd = FindVirtual(Enumerate());
            if (vdd == null) return (0, 0);
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(vdd.DeviceName, ENUM_CURRENT_SETTINGS, ref dm)) return (0, 0);
            return ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// 门控直采路径辅助：物理屏当前不是原生像素尺寸时，把物理主输出拉回原生档位。
    /// 只改物理屏模式、不动拓扑；找不到匹配档位或提交失败时返回 false，由上层 Warn，不静默拉扁。
    /// </summary>
    public static bool RestorePhysicalToNative(int nativeW, int nativeH, out string detail)
    {
        detail = string.Empty;
        try
        {
            var all = Enumerate();
            var vdd = FindVirtual(all);
            Display? phys = null;
            foreach (var d in all)
            {
                if (!d.Attached) continue;
                if (vdd != null && string.Equals(d.DeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                phys = d;
                break;
            }
            if (phys is null) { detail = "没有找到物理输出"; return false; }

            var cur = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(phys.DeviceName, ENUM_CURRENT_SETTINGS, ref cur))
            {
                detail = "读取物理屏当前模式失败";
                return false;
            }

            if (cur.dmPelsWidth == (uint)nativeW && cur.dmPelsHeight == (uint)nativeH)
            {
                detail = $"物理屏已是原生 {nativeW}×{nativeH}";
                return true;
            }

            DEVMODE? target = null;
            for (int i = 0; ; i++)
            {
                var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (!EnumDisplaySettings(phys.DeviceName, i, ref dm)) break;
                if (dm.dmPelsWidth == (uint)nativeW && dm.dmPelsHeight == (uint)nativeH) { target = dm; break; }
            }
            if (target is null) { detail = $"物理屏模式表无原生档位 {nativeW}×{nativeH}"; return false; }

            var t = target.Value;
            t.dmPositionX = 0;
            t.dmPositionY = 0;
            t.dmFields |= DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
            int rc = ChangeDisplaySettingsEx(phys.DeviceName, ref t, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
            if (rc != 0) { detail = $"拉回原生档位提交失败 rc={rc}"; return false; }

            detail = $"物理屏已拉回原生 {nativeW}×{nativeH}";
            return true;
        }
        catch (Exception ex)
        {
            detail = "拉回原生档位异常：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 启动自愈：上一次被控端进程被强杀 / 服务被重启时，桌面可能还留在虚拟屏上，
    /// 用户回到机器前面就是一块没信号的屏。只要发现桌面上根本没有物理输出，就把所有输出扩展开，
    /// 再把物理屏设回 (0,0) 主屏——这也是"退出软件要恢复关屏"的最后一道兜底。
    /// 返回 true 表示这次真的做了修复。
    /// </summary>
    public static bool RestoreIfStuck(out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            List<Display> all;
            try { all = Enumerate(); } catch { return false; }

            var vdd = FindVirtual(all);
            Display? physical = null;
            foreach (var d in all)
            {
                if (!d.Attached) continue;
                if (vdd != null && string.Equals(d.DeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                physical = d;
                break;
            }

            if (physical != null) return false;

            Log.Warn("启动自检：桌面上没有任何物理输出（上次退出没还原），先把输出全部扩展开");
            DisplayTopology.ExtendAll();
            Thread.Sleep(2000);
            all = Enumerate();
            vdd = FindVirtual(all);
            foreach (var d in all)
            {
                if (!d.Attached) continue;
                if (vdd != null && string.Equals(d.DeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                physical = d;
                break;
            }

            if (physical == null)
            {
                detail = "扩展后仍然找不到物理输出，需要手动在显示设置里启用显示器";
                Log.Warn(detail);
                return false;
            }

            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            bool got = EnumDisplaySettings(physical.DeviceName, ENUM_REGISTRY_SETTINGS, ref dm)
                       || EnumDisplaySettings(physical.DeviceName, ENUM_CURRENT_SETTINGS, ref dm);
            if (!got)
            {
                detail = $"拿不到 {physical.DeviceName} 的显示模式";
                return false;
            }

            dm.dmPositionX = 0;
            dm.dmPositionY = 0;
            dm.dmFields |= DM_POSITION;
            int rc = ChangeDisplaySettingsEx(physical.DeviceName, ref dm, IntPtr.Zero,
                CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
            detail = $"已把物理屏 {physical.DeviceName} 接回桌面并把主屏还给它 rc={rc}";
            Log.Ok(detail);

            // ExtendAll 会把**所有**输出一起挂到桌面，超级屏也跟着上来了。
            // 物理屏接回来之后立刻把虚拟屏摘掉，否则用户会看到"没开会话却多出一块看不见的屏"。
            if (DetachVirtualIfAttached(out string dv)) detail += "，" + dv;

            return rc == 0;
        }
    }

    /// <summary>
    /// 把虚拟屏（超级屏）从桌面上摘掉，不管当前是不是虚拟屏模式。
    /// 退出软件、服务重启、强杀后自检都要调它：虚拟屏不该在没有会话时留在桌面上。
    /// </summary>
    public static bool DetachVirtualIfAttached(out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            try
            {
                var all = Enumerate();
                var vdd = FindVirtual(all);
                if (vdd == null)
                {
                    detail = "没有虚拟屏设备";
                    // 顺手把当前输出打出来：真出问题时能直接看出是"没枚举到"还是"枚举到了但没认成虚拟屏"
                    string list = all.Count == 0
                        ? "枚举为空"
                        : string.Join("、", all.ConvertAll(d => $"{d.DeviceName}={d.DeviceString}{(d.Attached ? "(挂桌面)" : "")}"));
                    Log.Warn($"摘虚拟屏：没识别出虚拟屏设备，当前输出 {list}");
                    return false;
                }

                if (!vdd.Attached)
                {
                    detail = $"虚拟屏 {vdd.DeviceName} 本来就没挂在桌面";
                    return false;
                }

                // 第一选择：走 CCD 整表提交（真正让桌面变回去）。
                if (DisplayTopology.DetachVirtual(vdd.DeviceName, out string topoDetail))
                {
                    detail = topoDetail;
                    return true;
                }

                Log.Warn($"CCD 摘虚拟屏没成功，退回注册表方式：{topoDetail}");

                int rc = ChangeDisplaySettingsEx(vdd.DeviceName, IntPtr.Zero, IntPtr.Zero,
                    CDS_UPDATEREGISTRY, IntPtr.Zero);
                detail = $"已把虚拟屏 {vdd.DeviceName} 摘出桌面 rc={rc}（仅写入注册表，需重新登录生效）";
                if (rc == 0) Log.Ok(detail);
                else Log.Warn(detail);
                return false;
            }
            catch (Exception ex)
            {
                detail = "摘出虚拟屏失败：" + ex.Message;
                Log.Warn(detail);
                return false;
            }
        }
    }

    /// <summary>确认画面已经接上，撤掉兜底定时器。</summary>
    public static void Confirm()
    {
        lock (Gate)
        {
            _safetyTimer?.Dispose();
            _safetyTimer = null;
            _confirmed = true;
        }
    }

    /// <summary>
    /// 第二阶段：确认虚拟屏上已经在稳定出帧之后，才把物理输出逐个摘出拓扑（物理屏熄屏/无信号）。
    /// 返回摘掉的块数；0 表示没摘到（此时保持物理屏亮着，画面不受影响）。
    /// </summary>
    public static int DetachPhysical(out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            var all = Enumerate();
            var vdd = FindVirtual(all);
            Detached.Clear();

            foreach (var d in all)
            {
                if (!d.Attached) continue;
                if (vdd != null && string.Equals(d.DeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;

                int rc = ChangeDisplaySettingsEx(d.DeviceName, IntPtr.Zero, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
                if (rc == 0)
                {
                    Detached.Add(d.DeviceName);
                    Log.Ok($"已摘出物理输出：{d.DeviceName}（{d.DeviceString}）");
                }
                else
                {
                    Log.Warn($"摘出物理输出失败：{d.DeviceName} rc={rc}");
                }
            }

            if (Detached.Count == 0)
            {
                detail = "没有摘到物理输出（可能系统拒绝了拓扑变更）";
                return 0;
            }

            // 摘完立即确认主屏仍在虚拟屏上，否则把虚拟屏重新设为 0,0 主屏
            if (vdd != null)
            {
                var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (EnumDisplaySettings(vdd.DeviceName, ENUM_CURRENT_SETTINGS, ref dm))
                {
                    dm.dmPositionX = 0;
                    dm.dmPositionY = 0;
                    dm.dmFields |= DM_POSITION;
                    ChangeDisplaySettingsEx(vdd.DeviceName, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
                }
            }

            detail = $"物理输出已断开 {Detached.Count} 块，桌面留在虚拟屏";
            Log.Ok(detail);
            return Detached.Count;
        }
    }

    /// <summary>恢复物理输出并退回原来的主屏。</summary>
    public static bool TryExit(out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
            _safetyTimer?.Dispose();
            _safetyTimer = null;
            _active = false;
            _confirmed = false;

            // 优先走 CCD 整份恢复：一次提交"物理屏 active + 虚拟屏 inactive"，
            // 物理屏立刻重新点亮，也不会像逐块恢复那样被系统半路挂回。
            if (DisplayTopology.RestorePhysical(out string restoreDetail))
            {
                Detached.Clear();
                detail = restoreDetail;

                // 退出后必须把虚拟屏从桌面上摘掉，否则桌面会一直"扩展"到一块看不见的屏上：
                // 鼠标能滑进那片空白、窗口可能跑过去，用户会以为分辨率/缩放出问题了。
                try
                {
                    var all = Enumerate();
                    var vddExit = FindVirtual(all);
                    if (vddExit != null && vddExit.Attached)
                    {
                        int rc = ChangeDisplaySettingsEx(vddExit.DeviceName, IntPtr.Zero, IntPtr.Zero,
                            CDS_UPDATEREGISTRY, IntPtr.Zero);
                        Log.Info($"已把超级屏摘出桌面（{vddExit.DeviceName} rc={rc}），桌面只剩物理屏");
                        detail += $"，超级屏已摘出桌面 rc={rc}";
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"摘出超级屏失败：{ex.Message}");
                }

                return true;
            }

            Log.Warn($"CCD 恢复失败，退回逐块恢复：{restoreDetail}");

            if (Detached.Count == 0)
            {
                // 新流程只把主屏让给了虚拟屏、没摘物理屏：退出时把主屏还回去即可
                var all = Enumerate();
                var vdd = FindVirtual(all);
                Display? phys = null;
                foreach (var d in all)
                {
                    if (!d.Attached) continue;
                    if (vdd != null && string.Equals(d.DeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                    phys = d;
                    break;
                }

                if (phys != null)
                {
                    var pdm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                    bool okMode = EnumDisplaySettings(phys.DeviceName, ENUM_CURRENT_SETTINGS, ref pdm)
                                  || EnumDisplaySettings(phys.DeviceName, ENUM_REGISTRY_SETTINGS, ref pdm);
                    if (okMode)
                    {
                        pdm.dmPositionX = 0;
                        pdm.dmPositionY = 0;
                        pdm.dmFields |= DM_POSITION;
                        ChangeDisplaySettingsEx(phys.DeviceName, ref pdm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
                        Log.Ok($"已把主屏还给物理屏：{phys.DeviceName}");
                    }
                }

                detail = "已退回物理屏";
                return true;
            }

            string? first = null;
            foreach (string dev in Detached.ToArray())
            {
                var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                bool got = EnumDisplaySettings(dev, ENUM_REGISTRY_SETTINGS, ref dm)
                           || EnumDisplaySettings(dev, ENUM_CURRENT_SETTINGS, ref dm);
                if (!got) continue;

                dm.dmFields |= DM_POSITION;
                if (first == null)
                {
                    dm.dmPositionX = 0;
                    dm.dmPositionY = 0;
                    dm.dmFields |= DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
                    first = dev;
                    ChangeDisplaySettingsEx(dev, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
                }
                else
                {
                    dm.dmPositionX = 0;
                    dm.dmPositionY = 0;
                    ChangeDisplaySettingsEx(dev, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
                }

                Log.Ok($"已恢复输出：{dev} {dm.dmPelsWidth}x{dm.dmPelsHeight}@{dm.dmDisplayFrequency}");
            }

            Detached.Clear();
            detail = "物理显示器已恢复";
            return true;
        }
    }

    /// <summary>
    /// 用系统自带的 DisplaySwitch /extend 把摘出桌面的输出挂回桌面。
    /// 为什么用外挂命令而不是 CCD：本机 SDC_TOPOLOGY_EXTEND 提交恒 rc=87（带 0x8000 也拒），
    /// 而 DisplaySwitch 由系统自己拼配置，实测能把 \\.\DISPLAY123 挂回桌面。
    /// 只负责"触发 + 等它退出"，成不成由调用方的 WaitForOnDesktop 判定。
    /// </summary>
    private static bool ExtendViaDisplaySwitch()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("C:\\Windows\\System32\\DisplaySwitch.exe", "/extend")
            {
                UseShellExecute = true,
                CreateNoWindow = true,
            };
            var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(3000);
            Log.Info("已执行 DisplaySwitch /extend（系统扩展命令）");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"DisplaySwitch /extend 执行失败：{ex.Message}");
            return false;
        }
    }

    private static bool ApplyMode(string deviceName, int width, int height, int fps)
    {
        var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref current))
        {
            // 被摘出桌面的虚拟屏常常拿不到 ENUM_CURRENT_SETTINGS（已连接=False），
            // 拿不到就只能退回注册表里那份，否则连"当前多大"都不知道、直接放弃套模式。
            if (!EnumDisplaySettings(deviceName, ENUM_REGISTRY_SETTINGS, ref current)) return false;
        }

        uint wantW = (uint)(width > 0 ? width : (int)current.dmPelsWidth);
        uint wantH = (uint)(height > 0 ? height : (int)current.dmPelsHeight);
        uint wantFps = (uint)(fps > 0 ? fps : (int)current.dmDisplayFrequency);

        if (current.dmPelsWidth == wantW && current.dmPelsHeight == wantH
            && (fps <= 0 || current.dmDisplayFrequency == wantFps))
        {
            // 已经在目标档上：这一档是精确命中，必须把"降级"标记清掉，
            // 否则上一档留下的 已降级 说明会挂到这一档的回执上（用户会看到"已降级到 3440×1440"）。
            LastModeWidth = (int)current.dmPelsWidth;
            LastModeHeight = (int)current.dmPelsHeight;
            LastModeHz = (int)current.dmDisplayFrequency;
            LastModeDegraded = false;
            LastModeNote = string.Empty;
            return true;
        }

        // 虚拟屏只报有限几档，用户要的尺寸未必存在。P1-D 改成"放大档梯子 + 明确降级链"：
        // 规则全部收在 VirtualModeLadder（纯函数、有单测）里，这里只负责把驱动模式表喂进去、
        // 再把选中的那一档套上去。允许 target 大于物理屏原生（放大档），驱动不支持时降级并写明原因。
        var modeTable = new List<string>();
        var entries = new List<DisplayModeEntry>();
        var devModes = new List<DEVMODE>();

        for (int i = 0; i < 400; i++)
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(deviceName, i, ref dm)) break;

            modeTable.Add($"{dm.dmPelsWidth}×{dm.dmPelsHeight}@{dm.dmDisplayFrequency}");
            entries.Add(new DisplayModeEntry((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency));
            devModes.Add(dm);
        }

        // 这一行是"驱动到底吃没吃到 vdd_settings.xml"的唯一判据：
        // 档数 + 目标档在不在 + 放大档命中情况，缺一项都看不出现场到底卡在驱动还是卡在代码。
        bool hasTarget = false;
        foreach (var e in entries)
        {
            if (e.Width == (int)wantW && e.Height == (int)wantH) { hasTarget = true; break; }
        }

        Log.Info($"[模式表] {deviceName} 共 {modeTable.Count} 档，含目标档 {wantW}×{wantH}={(hasTarget ? "是" : "否")}："
                 + $"{string.Join(", ", modeTable)}");

        if (!hasTarget)
        {
            // 缺档时把"放大档有没有"一次列清楚：3440×1440 / 4K / 5K / 8K 逐档标有/无。
            // 加了 vdd_settings.xml 却还是"否"，就是驱动没重载（要 Disable/Enable 或重装 INF）。
            var tierTxt = new System.Text.StringBuilder();
            foreach (var (tw, th) in VirtualModeLadder.UpscaleTiers)
            {
                bool hit = false;
                foreach (var e in entries)
                {
                    if (e.Width == tw && e.Height == th) { hit = true; break; }
                }

                if (tierTxt.Length > 0) tierTxt.Append('，');
                tierTxt.Append($"{tw}×{th}={(hit ? "有" : "无")}");
            }

            Log.Warn($"[模式表] 缺档 {wantW}×{wantH}：表内放大档 {tierTxt}");
        }

        var pick = VirtualModeLadder.Pick((int)wantW, (int)wantH, (int)wantFps, entries);
        if (pick.Degraded)
        {
            Log.Warn($"[降级] {deviceName} 请求 {wantW}×{wantH}@{wantFps} → 降级链 {pick.Chain}，"
                     + $"实际 {pick.Width}×{pick.Height}@{pick.Hz}：{pick.Reason}");
        }

        DEVMODE? chosen = null;
        foreach (var dm in devModes)
        {
            if (dm.dmPelsWidth != (uint)pick.Width || dm.dmPelsHeight != (uint)pick.Height) continue;
            if (pick.Hz > 0 && dm.dmDisplayFrequency == (uint)pick.Hz)
            {
                chosen = dm;
                break;
            }

            chosen ??= dm;
        }

        var target = chosen ?? current;
        target.dmPositionX = 0;
        target.dmPositionY = 0;
        target.dmFields |= DM_POSITION;

        int rc = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
        if (rc != 0)
        {
            // 有些驱动不接受单独 SET_PRIMARY，退回只套模式
            rc = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        }

        bool ratioChanged = target.dmPelsWidth != wantW || target.dmPelsHeight != wantH;
        string ratioNote = string.Empty;
        if (ratioChanged)
        {
            // P1-1：回退最近档时必须标出实际比例，禁止静默拉扁。
            double wantRatio = wantH > 0 ? (double)wantW / wantH : 0;
            double actualRatio = target.dmPelsHeight > 0 ? (double)target.dmPelsWidth / target.dmPelsHeight : 0;
            ratioNote = $"（请求 {wantW}×{wantH}@{wantFps} 比例 {wantRatio:F3}，驱动无此模式，取最接近档 "
                        + $"{target.dmPelsWidth}×{target.dmPelsHeight} 比例 {actualRatio:F3}，宽高比已变）";
        }

        Log.Info($"虚拟屏模式：{deviceName} → {target.dmPelsWidth}×{target.dmPelsHeight}@{target.dmDisplayFrequency}"
                 + ratioNote + $" rc={rc}");

        // 把"真实落下的模式"与降级说明记下来，供上层（TryEnter / ApplyActiveMode → 回执）
        // 如实汇报。档位名和生效模式不一致时绝不许静默——用户就是被"选了 3440×1440、实际还是别的"
        // 坑过一次，所以这条必须一路传到控制端界面上。
        LastModeWidth = (int)target.dmPelsWidth;
        LastModeHeight = (int)target.dmPelsHeight;
        LastModeHz = (int)target.dmDisplayFrequency;

        // "提交成功"和"请求的档位真的落下"是两件事，以前混成了一个 true：
        // 驱动没有 3440×1440 时梯子退到 2560×1440，ChangeDisplaySettingsEx 返回 0，
        // 于是 Callsite 把这一档当成功上报，现场日志就是
        //   `[降级] … 实际 2560×1440：驱动模式表不支持 3440×1440` 紧跟 `改分辨率 3440×1440 → 成功`。
        // 用户看到"选了 3440×1440、画面没变"的第一根因就在这。现在只有 rc==0 且落下的宽高
        // 正好等于请求宽高，才算精确命中；否则 LastModeDegraded 为真，由上层如实报 FAIL。
        bool exactNow = target.dmPelsWidth == wantW && target.dmPelsHeight == wantH;
        LastModeDegraded = rc == 0 && (!exactNow || pick.Degraded);
        if (pick.Degraded)
        {
            LastModeNote = $"已降级到 {target.dmPelsWidth}×{target.dmPelsHeight}@{target.dmDisplayFrequency}"
                           + $"（请求 {wantW}×{wantH}@{wantFps}，{pick.Reason}）";
        }
        else if (ratioChanged)
        {
            LastModeNote = $"已降级到 {target.dmPelsWidth}×{target.dmPelsHeight}（{ratioNote}）";
        }
        else
        {
            LastModeNote = string.Empty;
        }

        return rc == 0;
    }

    /// <summary>最近一次 ApplyMode 真正落下的模式与降级说明（0 = 还没套过）。</summary>
    public static int LastModeWidth { get; private set; }

    public static int LastModeHeight { get; private set; }

    public static int LastModeHz { get; private set; }

    /// <summary>非空表示"请求档位没套上、已降级"，文字直接写进回执给用户看。</summary>
    public static string LastModeNote { get; private set; } = string.Empty;

    /// <summary>
    /// true = 最近一次 <see cref="ApplyMode"/> 提交成功（rc=0），但落下的宽高不是请求的宽高
    /// （驱动模式表里没有那一档，梯子退到了别的档）。上层必须据此报 FAIL，不许打"成功"。
    /// </summary>
    public static bool LastModeDegraded { get; private set; }

    /// <summary>读当前模式宽高（只比宽高：频率由 ApplyMode 的阶梯自己兜底）。</summary>
    private static bool TryGetCurrentMode(string deviceName, out int width, out int height)
    {
        width = 0;
        height = 0;
        var cur = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref cur)) return false;
        width = (int)cur.dmPelsWidth;
        height = (int)cur.dmPelsHeight;
        return true;
    }

    private static bool IsOnDesktop(List<Display> all, string deviceName)
    {
        foreach (var d in all)
        {
            if (d.Attached && string.Equals(d.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    /// O1 条件等待：轮询目标输出是否挂回桌面，上限 timeoutMs（就绪即继续，不再固定睡满）。
    /// </summary>
    private static bool WaitForOnDesktop(string deviceName, int timeoutMs)
    {
        var sw = Environment.TickCount64;
        while (Environment.TickCount64 - sw < timeoutMs)
        {
            var all = Enumerate();
            if (IsOnDesktop(all, deviceName)) return true;
            Thread.Sleep(50);
        }

        return false;
    }

    private static Display? FindVirtual(List<Display> all)
    {
        // 2026-12-12 真机修正：虚拟屏平时是"摘出桌面"的（服务退出兜底/上次关屏都这么做），
        // 这时它的 ATTACHED_TO_DESKTOP 位是 0。旧代码 `if (!d.Attached) continue;` 于是直接
        // 认不出它 → TryEnter 在 179 行就返回"这台机器上没有虚拟显示器"，关闭屏幕和
        // 非原生分辨率的虚拟屏分支整条失效（MENGYAN 实测：关闭屏幕 3 连击全失败、
        // [门控] path=TryEnter elapsedMs=4 秒退直采）。
        // 改为"优先已挂桌面的，摘出桌面的作为候选"，交给后续 ExtendAll 把它挂回来。
        Display? detached = null;
        foreach (var d in all)
        {
            if (VirtualScreenMatcher.IsVirtual(d.DeviceId, d.DeviceString))
            {
                if (d.Attached) return d;
                detached ??= d;
            }
        }

        return detached;
    }

    private static List<Display> Enumerate()
    {
        var list = new List<Display>();
        // 上限必须给足：这台机器的显示适配器早就超过 16 个（Oray ×5、MuMu ×2、GameViewer ×2、
        // NVIDIA ×4、AMD ×5…），虚拟屏被排到索引 20 以后（实测 \\.\DISPLAY123）。
        // 16 会让 FindVirtual 永远返回 null → 关闭屏幕一路掉到 SC_MONITORPOWER（屏还亮着、1fps）。
        for (int i = 0; i < 128; i++)
        {
            var dd = NewDisplayDevice();
            if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
            // 0x1 = DISPLAY_DEVICE_ATTACHED_TO_DESKTOP，0x4 = DISPLAY_DEVICE_PRIMARY_DEVICE。
            // 之前这里错写成了 0x4 当"已连接"，结果只有主屏被认成"已连接"，
            // 虚拟屏（在扩展位上、不是主屏）永远被过滤掉 → FindVirtual 一路返回 null，
            // 增强档从来没被执行过（日志里只有老分支）。2026-12-11 定位。
            bool attached = (dd.StateFlags & 0x1) != 0 && (dd.StateFlags & 0x8) == 0;
            list.Add(new Display(dd.DeviceName, dd.DeviceString, dd.DeviceID, attached));
        }

        return list;
    }

    private static DISPLAY_DEVICE NewDisplayDevice()
        => new() { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
}