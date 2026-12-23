using System.Runtime.InteropServices;
using LanRemote.Agent.Capture;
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
            // 虚拟屏刷新率至少建 120Hz：控制端握手时按屏刷新率决定 120fps 档是否可用，
            // 若随建流 60fps 建成 60Hz，控制端会直接置灰 120 档，用户永远切不上去。
            // WGC 抓屏跟随虚拟屏刷新率，后续请求 120fps 时屏已是 120Hz，可真实出 120 帧。
            if (fps < 120) fps = 120;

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

            // 断电兜底：切之前先把"原拓扑 + 进行中"落盘。正常退出会删掉这份标记；
            // 只要它残留在盘上（断电/强杀/蓝屏/服务被 kill），下次启动就知道"上次没正常收尾"，
            // 先把物理屏救回来再进业务——这是唯一能兜住"机器重启后物理屏全黑"的手段。
            DisplaySelfHeal.WriteMarker($"TryEnter 进入虚拟屏 {vdd.DeviceName}", vdd.DeviceName);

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
                // 2026-12-18 现场：04:23:10 这一挂回链路一轮全失败（虚拟屏刚退出、驱动实例还在重建），
                // 6 秒后同样的调用却成功——纯时序。所以这里不再"一轮不成即判死"，按轮重试，
                // 每轮重新枚举设备（驱动重建后设备名会变），最多三轮、轮间 600ms。
                bool back = false;
                string actDetail = string.Empty;
                for (int round = 1; round <= 3 && !back; round++)
                {
                    if (round > 1)
                    {
                        Thread.Sleep(600);
                        all = Enumerate();
                        vdd = FindVirtual(all) ?? vdd;
                        Log.Warn($"虚拟屏挂回桌面：第 {round} 轮重试（{vdd.DeviceName}）");
                    }

                    // O1：只有真挂上才值得等那 1500ms。
                    back = ExtendViaDisplaySwitch() && WaitForOnDesktop(vdd.DeviceName, 1500);
                    if (!back)
                    {
                        back = DisplayTopology.ExtendAll() && WaitForOnDesktop(vdd.DeviceName, 1500);
                    }
                    if (!back)
                    {
                        // 2026-12-12 真机：SDC_TOPOLOGY_EXTEND 在这台机器上被拒（rc=87，带不带 0x8000 都拒），
                        // 摘出桌面后的虚拟屏只能自己翻 ACTIVE 位挂回来。
                        Log.Warn($"扩展开没能把虚拟屏挂回桌面（第 {round} 轮），改用显式激活");
                        back = DisplayTopology.ActivateVirtual(vdd.DeviceName, width, height, out actDetail)
                               && WaitForOnDesktop(vdd.DeviceName, 1500);
                        if (!back) Log.Warn($"显式激活也失败（第 {round} 轮）：{actDetail}");
                    }
                }

                if (!back)
                {
                    detail = "虚拟显示器没有挂到桌面（扩展与显式激活连试 3 轮都失败），先手动在显示设置里启用它";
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
            //
            // 提交用的宽高必须是"读回来的实际模式"（可能已同比例降级），不是请求值：
            // 拓扑与源模式对不上时 SetDisplayConfig 会拒，且会出现"拓扑写 3440×1440、实际源模式 2560×1600"的分裂。
            int topoW = appliedW > 0 ? appliedW : width;
            int topoH = appliedH > 0 ? appliedH : height;
            int topoHz = LastModeHz > 0 ? LastModeHz : fps;
            bool ok = DisplayTopology.SwitchToSingle(vdd.DeviceName, topoW, topoH, topoHz, out string ccdDetail);
            if (!ok)
            {
                Log.Warn($"切虚拟屏失败（{ccdDetail}），扩展开重挂后重试一次");
                // O1：扩展开失败是同步 rc，只有成功才值得等 1500ms。
                if (!(DisplayTopology.ExtendAll() && WaitForOnDesktop(vdd.DeviceName, 1500))
                    && !IsOnDesktop(all, vdd.DeviceName))
                {
                    DisplayTopology.ActivateVirtual(vdd.DeviceName, topoW, topoH, out _);
                    WaitForOnDesktop(vdd.DeviceName, 1500);
                }
                all = Enumerate();
                vdd = FindVirtual(all) ?? vdd;
                ok = DisplayTopology.SwitchToSingle(vdd.DeviceName, topoW, topoH, topoHz, out ccdDetail);
            }

            if (!ok)
            {
                // 拓扑提交被拒：此刻物理屏其实还亮着（什么都没变），所以这里不回灌原拓扑，
                // 只如实报失败。上层会把这一档标 FAIL 并保持"未进超级屏"的状态。
                detail = $"显示拓扑切换失败：{ccdDetail}";
                Log.Error("[切档] FAIL：" + detail);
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
            int aw = 0, ah = 0, ahz = 0;
            bool haveActual = TryGetCurrentMode(vddNow.DeviceName, out aw, out ah, out ahz);
            string actualTxt = haveActual ? $"{aw}×{ah}@{ahz}" : "尺寸未知";
            bool degraded = haveActual && width > 0
                            && (aw != width || ah != height || (fps > 0 && ahz > 0 && ahz != fps));
            if (haveActual)
            {
                // 挂回拓扑、提交 CCD 之后系统可能又改过一次模式，所以这里以实测为准重置事实：
                // 编码尺寸锁定、回执、[切档] 日志都只读这些字段，绝不再各自算一遍。
                LastModeWidth = aw;
                LastModeHeight = ah;
                if (ahz > 0) LastModeHz = ahz;
                LastModeDegraded = degraded;
                if (degraded && LastModeNote.Length == 0)
                {
                    LastModeNote = $"已降级到 {aw}×{ah}@{ahz}Hz（请求 {width}×{height}@{fps}Hz，驱动/拓扑未保持该档）";
                }
            }
            string degradeTxt = degraded
                ? $"，{(LastModeNote.Contains($"{aw}×{ah}", StringComparison.Ordinal) ? LastModeNote : $"已降级到 {aw}×{ah}@{ahz}Hz（请求 {width}×{height}@{fps}Hz）")}"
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
            if (fps < 120) fps = 120;

            // 虚拟屏的设备名会在换模式/重建桌面后重新编号（实测 \\.\DISPLAY38 → \\.\DISPLAY39），
            // 缓存名字不刷新时后续续切会对着已失效的名字调 EnumDisplaySettings，直接判失败。
            string? dev = RefreshVirtualDeviceName();
            if (string.IsNullOrEmpty(dev))
            {
                detail = "找不到超级屏设备";
                return false;
            }

            // 已是请求的宽高（读回值一致）就跳过重复换模式：避免重发的 DisplayMode 指令再次提交
            // 拓扑/重建桌面，减少虚拟屏反复重建带来的链路抖动。
            // 但刷新率必须一起比：2026-12-13 用户从 60 切 120 没反应，就是这里只看宽高、
            // 把"同尺寸不同 Hz"当成"已在目标档"直接返回了。
            // 同时必须以驱动当前实测模式为准，防止缓存与实际不一致时把"没切"当"已切"跳过。
            bool actualMatches = TryGetCurrentMode(dev, out int curW, out int curH, out int curHz)
                && curW == width && curH == height && (fps <= 0 || curHz == 0 || curHz == fps);
            if (LastModeWidth == width && LastModeHeight == height
                && (fps <= 0 || LastModeHz == fps) && actualMatches)
            {
                if (curHz > 0) LastModeHz = curHz;
                detail = $"超级屏已是 {width}×{height}@{LastModeHz}，跳过重复换模式";
                LastModeDegraded = false;
                return true;
            }

            bool ok = ApplyMode(dev, width, height, fps);

            // 回执必须报"真实生效的模式"，而不是"请求的档位"：把驱动实际落下的尺寸读回来，
            // 与请求不一致就把降级原因一起带出去（界面写"已降级到 X"），绝不允许静默。
            int aw = 0, ah = 0, ahz = 0;
            bool haveActual = ok && TryGetCurrentMode(dev, out aw, out ah, out ahz);
            if (!haveActual)
            {
                aw = width;
                ah = height;
                ahz = fps;
            }
            if (ahz > 0) LastModeHz = ahz;

            string actualTxt = $"{aw}×{ah}@{LastModeHz}";
            bool degraded = aw != width || ah != height
                || (fps > 0 && LastModeHz > 0 && LastModeHz != fps);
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
                  + (degraded && LastModeNote.Length == 0
                      ? $"（已降级到 {aw}×{ah}@{LastModeHz}Hz，请求 {width}×{height}@{fps}Hz）" : string.Empty)
                : $"超级屏 {dev} 切 {width}×{height}@{fps} 失败";

            if (ok)
            {
                // 换模式会重建桌面，IddCx 设备有时会重新编号，按设备 ID 再认一次
                // （即便系统重新编号滞后，下一次 ApplyActiveMode 开头还会再按枚举刷新，不依赖缓存名）。
                RefreshVirtualDeviceName();
                var all = Enumerate();

                // 换模式时 Windows 有概率把物理屏重新挂回拓扑（尤其 DWM 重建那次），
                // 这一步把"只留虚拟屏"再提交一次：用户口径是物理屏必须一直保持关闭，不许自己亮回来。
                int topoW = LastModeWidth > 0 ? LastModeWidth : width;
                int topoH = LastModeHeight > 0 ? LastModeHeight : height;
                bool physBack = false;
                foreach (var d in all)
                {
                    if (d.Attached && !string.Equals(d.DeviceName, VirtualDeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        physBack = true;
                        break;
                    }
                }

                if (physBack)
                {
                    Log.Warn("[拓扑] 换模式后物理屏疑似回到拓扑，重新提交「只留虚拟屏」");
                    if (!DisplayTopology.SwitchToSingle(VirtualDeviceName!, topoW, topoH, LastModeHz > 0 ? LastModeHz : fps, out string reCcd))
                    {
                        Log.Error($"[拓扑] FAIL：物理屏重新挂回且再提交失败：{reCcd}");
                    }
                }
            }

            Log.Info(detail);
            return ok;
        }
    }

    /// <summary>
    /// 虚拟屏内请求的尺寸建不出来时的兜底：吸附到驱动支持表里最接近的一档，<b>保持虚拟屏在位</b>。
    ///
    /// 2026-12-21 现场（用户手动点出来的缺陷）：客户端「其他分辨率」里有一档是按原生等比 0.75 派生的
    /// 2576×1080（非标准档，因为 3440×0.75=2580、/8 取整后是 2576），虚拟屏建不出这个精确模式 →
    /// 整档判失败 → 客户端看门狗把输出模式打回「跟随被控端」→ 虚拟屏被摘，
    /// 用户原话就是「切换其他分辨率的时候直接退出了虚拟屏，没办法进行下一步」。
    /// 这里改成：吸附到最接近的支持模式并如实回报吸附结果，虚拟屏绝不因为"这一档没有"而退出。
    /// </summary>
    public static bool TrySnapNearest(int wantW, int wantH, int fps, out int gotW, out int gotH, out string detail)
    {
        gotW = 0;
        gotH = 0;
        detail = string.Empty;
        lock (Gate)
        {
            if (!_active)
            {
                detail = "当前不在超级屏模式";
                return false;
            }

            string? dev = RefreshVirtualDeviceName();
            if (string.IsNullOrEmpty(dev))
            {
                detail = "找不到超级屏设备";
                return false;
            }

            List<(int W, int H, int Hz)> modes;
            try
            {
                modes = DisplayDevices.Modes(dev);
            }
            catch (Exception ex)
            {
                detail = "枚举超级屏模式失败：" + ex.Message;
                return false;
            }

            if (modes.Count == 0)
            {
                detail = "超级屏没有任何可用模式";
                return false;
            }

            double wantAspect = wantH > 0 ? (double)wantW / wantH : 0;
            long wantArea = (long)wantW * wantH;

            // 打分：先比"宽高比差"，再比"面积差"，同等条件下优先带上请求的刷新率。
            (int W, int H, int Hz) best = modes[0];
            double bestScore = double.MaxValue;
            foreach (var m in modes)
            {
                if (m.W <= 0 || m.H <= 0) continue;
                double aspectDiff = Math.Abs((double)m.W / m.H - wantAspect);
                double areaDiff = wantArea > 0
                    ? Math.Abs((double)((long)m.W * m.H - wantArea)) / wantArea
                    : 0;
                double hzPenalty = (fps > 0 && m.Hz != fps) ? 0.02 : 0;
                double score = aspectDiff * 4 + areaDiff + hzPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = m;
                }
            }

            if (best.W <= 0 || best.H <= 0)
            {
                detail = "超级屏没有可用模式";
                return false;
            }

            bool ok = ApplyActiveMode(best.W, best.H, fps, out string applyDetail);
            gotW = LastModeWidth > 0 ? LastModeWidth : best.W;
            gotH = LastModeHeight > 0 ? LastModeHeight : best.H;
            detail = $"请求 {wantW}×{wantH} 无精确模式 → 吸附到 {best.W}×{best.H}@{best.Hz}Hz"
                     + $"（读回 {gotW}×{gotH}@{LastModeHz}）{(ok ? string.Empty : "，设模式失败：" + applyDetail)}";
            Log.Warn("[切档] " + detail);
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
    /// 启动自愈：上一次被控端进程被强杀 / 服务被重启 / 机器被强制关机时，桌面可能还留在虚拟屏上，
    /// 用户回到机器前面就是一块没信号的屏。
    ///
    /// 2026-12-18 现场修正：这段逻辑以前在这里判"有没有物理屏"，判到了却仍然走
    /// <see cref="DetachVirtualIfAttached(bool, out string)"/> 的**非** force 分支，
    /// 于是被白名单挡死（日志：「启动自检：拒绝摘虚拟屏 \\.\DISPLAY36：它是本软件的抓屏目标（白名单保护）」），
    /// 物理屏永远回不来。现在整段交给 <see cref="DisplaySelfHeal.ForceRestorePhysical"/>：
    /// 判据是"物理屏在不在活动拓扑"，一块都没有时白名单失效（那是异常退出后的残留，不是正在跑的抓屏目标）。
    /// 返回 true 表示这次真的做了修复。
    /// </summary>
    public static bool RestoreIfStuck(out string detail)
    {
        // 物理屏在活动拓扑里：不是"被困在黑屏"的那种残留，保持原有语义不动它。
        var all = Enumerate();
        var vdd = FindVirtual(all);
        foreach (var d in all)
        {
            if (!d.Attached) continue;
            if (vdd != null && string.Equals(d.DeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;
            detail = string.Empty;
            return false;
        }

        return DisplaySelfHeal.ForceRestorePhysical(out detail);
    }

    /// <summary>
    /// 把虚拟屏（超级屏）从桌面上摘掉，不管当前是不是虚拟屏模式。
    /// 退出软件、服务重启、强杀后自检都要调它：虚拟屏不该在没有会话时留在桌面上。
    /// </summary>
    public static bool DetachVirtualIfAttached(out string detail) => DetachVirtualIfAttached(false, out detail);

    /// <summary>
    /// <paramref name="force"/>=false 时受白名单保护：自建虚拟屏（MTT VDD）就是本软件的抓屏目标，
    /// 一旦被从拓扑里摘掉，MTT 驱动不会主动重报 monitor arrival，targetAvailable 会永久为 0——
    /// 这块屏就废到下次设备重启（2026-12-16 现场踩过：摘一次 120 就再也起不来）。
    /// 只有明确 force（例如卸载/彻底还原）才允许真正摘掉。
    /// </summary>
    public static bool DetachVirtualIfAttached(bool force, out string detail)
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

                // 白名单保护：自建虚拟屏是抓屏目标，任何代码路径都不许把它摘掉
                if (!force && VddProvisioner.IsProtectedVdd(vdd.DeviceName))
                {
                    detail = $"拒绝摘虚拟屏 {vdd.DeviceName}：它是本软件的抓屏目标（白名单保护）";
                    Log.Info("[虚拟屏] " + detail);
                    return false;
                }

                // 第一选择：走 CCD 整表提交（真正让桌面变回去）。
                if (DisplayTopology.DetachVirtual(vdd.DeviceName, out string topoDetail))
                {
                    detail = topoDetail;
                    return true;
                }

                Log.Warn($"CCD 摘虚拟屏没成功，退回注册表方式：{topoDetail}");

                // 2026-12-21 现场定案：【自建虚拟屏绝不再走注册表兜底】。
                // ChangeDisplaySettingsEx(dev, NULL, CDS_UPDATEREGISTRY) 会把这块屏的显示配置
                // 从注册表里抹掉；MTT VDD（IddCx）不会主动重报 monitor arrival/mode，
                // 抹掉之后 CCD 里只剩一条"TgtAvail=1、SrcModeIdx/TgtModeIdx=-1"的死 path，
                // 之后任何 SetDisplayConfig（连空路径的 SDC_TOPOLOGY_EXTEND）都返回 87，
                // 直到设备重装或整机重启。12-16 踩过一次，12-20 23:55 又踩一次，
                // 两次都发生在"退出/自愈时还原物理屏"这条路上。
                // 所以只用 CCD（把 ACTIVE 位翻掉，path 与模式条目都保留），失败就如实报失败。
                if (VddProvisioner.IsProtectedVdd(vdd.DeviceName))
                {
                    detail = $"CCD 没能把 {vdd.DeviceName} 摘出桌面（{topoDetail}）；"
                             + "自建虚拟屏不再退回注册表抹除（会毁掉它的 CCD 模式注册），本次按未摘除上报";
                    Log.Warn("[虚拟屏] " + detail);
                    return false;
                }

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
                        // 2026-12-21 现场定案：这里原来是
                        //   ChangeDisplaySettingsEx(dev, NULL, CDS_UPDATEREGISTRY)
                        // 它会把这块屏的显示配置从注册表里抹掉 —— 对 MTT VDD（IddCx）来说，
                        // 抹掉之后 CCD 里只剩一条 TgtAvail=1、模式索引全 -1 的死 path，
                        // 从此所有 SetDisplayConfig 都 87（12-16、12-20 23:55 两次现场）。
                        // 退出时桌面已经在物理屏上，虚拟屏只需要"变非活动"，不需要从显示数据库消失。
                        // 所以只走 CCD（翻 ACTIVE 位，path 与模式条目都保留）。
                        if (DisplayTopology.DetachVirtual(vddExit.DeviceName, out string ccdDetach))
                        {
                            Log.Info($"已把超级屏摘出桌面（{vddExit.DeviceName}，CCD：{ccdDetach}），桌面只剩物理屏");
                            detail += "，超级屏已摘出桌面（CCD）";
                        }
                        else
                        {
                            Log.Warn($"超级屏没摘出桌面（保留注册，不再抹注册表）：{ccdDetach}");
                            detail += "，超级屏保留注册未摘除";
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"摘出超级屏失败：{ex.Message}");
                }

                WakePhysicalDisplay();
                DisplaySelfHeal.ClearMarker("TryExit（CCD 整份恢复）正常退出虚拟屏");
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
                WakePhysicalDisplay();
                DisplaySelfHeal.ClearMarker("TryExit（只还主屏）正常退出虚拟屏");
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

            // 到这里物理屏已经回来了：正常收尾完成，删掉"进行中"标记，
            // 否则下次启动会把它当成"上次没正常退出"，白跑一遍自愈（还可能把屏闪一下）。
            DisplaySelfHeal.ClearMarker("TryExit 正常退出虚拟屏");

            WakePhysicalDisplay();
            return true;
        }
    }

    /// <summary>
    /// 恢复物理输出拓扑只代表"显示器回到桌面"，不代表背光被点亮：
    /// 虚拟屏期间物理屏无信号，部分显示器/显卡会停在黑屏状态，
    /// 必须像显式点亮一样广播 MONITOR_ON 唤醒（此前只在控制端发 MonitorOn 且非虚拟屏分支才调用，退出常漏）。
    /// </summary>
    private static void WakePhysicalDisplay()
    {
        try
        {
            PowerControl.SetScreenOff(false);
            bool ok = PowerControl.MonitorOn(out string onDetail);
            Log.Info($"[虚拟屏] 已请求点亮物理屏：{(ok ? onDetail : "失败 " + onDetail)}");
        }
        catch (Exception ex)
        {
            Log.Warn($"[虚拟屏] 点亮物理屏失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 用系统自带的 DisplaySwitch /extend 把摘出桌面的输出挂回桌面。
    /// 为什么用外挂命令而不是 CCD：本机 SDC_TOPOLOGY_EXTEND 提交恒 rc=87（带 0x8000 也拒），
    /// 而 DisplaySwitch 由系统自己拼配置，实测能把 \\.\DISPLAY123 挂回桌面。
    /// 只负责"触发 + 等它退出"，成不成由调用方的 WaitForOnDesktop 判定。
    /// </summary>
    private static bool ExtendViaDisplaySwitch() => RunDisplaySwitch("/extend");

    /// <summary>
    /// 执行系统自带的显示切换命令（/internal 仅内置输出、/extend 扩展、/clone 复制、/external 仅外接）。
    ///
    /// 为什么必须有这一层：本机 CCD 的"只留一块屏"提交在异常退出后的残留状态下会被连拒
    /// （rc=87，四种 flag 组合全拒），而 DisplaySwitch 由系统自己拼配置，走的是同一条通道但不做
    /// supplied-config 校验，实测能改变拓扑。2026-12-18 现场（MENGYAN 断电重启后物理屏全黑），
    /// 用户在机器前唯一有效的手段就是 DisplaySwitch /internal —— 自愈路径必须也有这条等价兜底。
    /// </summary>
    public static bool RunDisplaySwitch(string mode)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(mode)) return false;
            if (!mode.StartsWith("/", StringComparison.Ordinal)) mode = "/" + mode;

            var psi = new System.Diagnostics.ProcessStartInfo("C:\\Windows\\System32\\DisplaySwitch.exe", mode)
            {
                UseShellExecute = true,
                CreateNoWindow = true,
            };
            var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(3000);
            Log.Info($"已执行 DisplaySwitch {mode}（系统级显示切换）");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"DisplaySwitch {mode} 执行失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 把桌面上第一块物理屏设成 (0,0) 主屏（不动尺寸，只搬位置 + 抢主屏标志）。
    /// 异常退出后主屏经常还留在虚拟屏上：只把物理屏挂回来而不还主屏，
    /// 用户看到的是"任务栏/桌面图标全跑到看不见的那块屏去了"。
    /// </summary>
    public static bool SetPhysicalPrimary(out string detail)
    {
        lock (Gate)
        {
            detail = string.Empty;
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

            if (phys is null)
            {
                detail = "桌面上没有物理屏，无法设主屏";
                return false;
            }

            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(phys.DeviceName, ENUM_CURRENT_SETTINGS, ref dm)
                && !EnumDisplaySettings(phys.DeviceName, ENUM_REGISTRY_SETTINGS, ref dm))
            {
                detail = $"读不到物理屏 {phys.DeviceName} 的显示模式";
                return false;
            }

            dm.dmPositionX = 0;
            dm.dmPositionY = 0;
            dm.dmFields |= DM_POSITION;
            int rc = ChangeDisplaySettingsEx(phys.DeviceName, ref dm, IntPtr.Zero,
                CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
            if (rc != 0)
            {
                // 少数驱动不接受单独 SET_PRIMARY，退回只写位置
                rc = ChangeDisplaySettingsEx(phys.DeviceName, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            }

            detail = rc == 0
                ? $"物理屏 {phys.DeviceName} 已设回 (0,0) 主屏"
                : $"物理屏 {phys.DeviceName} 设主屏 rc={rc}";
            return rc == 0;
        }
    }

    /// <summary>按当前枚举结果刷新虚拟屏设备名（防换模式后 \\.\DISPLAYxx 重新编号导致名字失效）。</summary>
    private static string? RefreshVirtualDeviceName()
    {
        try
        {
            var vdd = FindVirtual(Enumerate());
            if (vdd != null && !string.IsNullOrEmpty(vdd.DeviceName))
            {
                if (!string.Equals(VirtualDeviceName, vdd.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Info($"[虚拟屏] 设备名刷新：{VirtualDeviceName ?? "(空)"} → {vdd.DeviceName}");
                }
                VirtualDeviceName = vdd.DeviceName;
                return vdd.DeviceName;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[虚拟屏] 刷新设备名失败：{ex.Message}");
        }
        return VirtualDeviceName;
    }

    private static bool ApplyMode(string deviceName, int width, int height, int fps)
    {
        var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref current))
        {
            // 被摘出桌面的虚拟屏常常拿不到 ENUM_CURRENT_SETTINGS（已连接=False），
            // 拿不到就只能退回注册表里那份，否则连"当前多大"都不知道、直接放弃套模式。
            if (!EnumDisplaySettings(deviceName, ENUM_REGISTRY_SETTINGS, ref current))
            {
                // 名字可能在换模式后被系统重新编号：按设备 ID 重新认一次再试。
                string? fresh = RefreshVirtualDeviceName();
                if (string.IsNullOrEmpty(fresh)
                    || (!EnumDisplaySettings(fresh, ENUM_CURRENT_SETTINGS, ref current)
                        && !EnumDisplaySettings(fresh, ENUM_REGISTRY_SETTINGS, ref current)))
                {
                    return false;
                }
                deviceName = fresh;
            }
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
            LastModeExisted = true;
            LastModeReadback = $"{LastModeWidth}×{LastModeHeight}@{LastModeHz}";
            LastSubmitRc = 0;
            Log.Info($"[切档] 已在目标档：{deviceName} {LastModeReadback}（无需提交）");
            return true;
        }

        // 虚拟屏只报有限几档，用户要的尺寸未必存在。P1-D 改成"放大档梯子 + 明确降级链"：
        // 规则全部收在 VirtualModeLadder（纯函数、有单测）里，这里只负责把驱动模式表喂进去、
        // 再把选中的那一档套上去。允许 target 大于物理屏原生（放大档），驱动不支持时降级并写明原因。
        // 虚拟屏只报有限几档，用户要的尺寸未必存在。
        // 参考 RustDesk 的口径：模式必须先存在于驱动模式表里；不存在就先"加模式"（改 vdd_settings.xml
        // + 重启驱动实例），仍然不存在才降级——降级只允许"同宽高比且面积更小"的档，绝不改成别的比例。
        var entries = new List<DisplayModeEntry>();
        var devModes = new List<DEVMODE>();
        var modeTable = ReadModeTable(deviceName, entries, devModes);

        bool hasTarget = ModeTableHas(entries, (int)wantW, (int)wantH);
        LastModeExisted = hasTarget;
        LastModeTableSummary = $"{deviceName} 共 {modeTable.Count} 档，含目标档 {wantW}×{wantH}={(hasTarget ? "是" : "否")}";
        Log.Info($"[模式表] {LastModeTableSummary}" + (modeTable.Count > 0 ? "：" + string.Join(", ", modeTable) : string.Empty));

        if (!hasTarget)
        {
            // 缺档：先补模式，再重启驱动，然后轮询"这一档真的出现在 EnumDisplaySettings 里"
            bool ensured = VddModeSource.Ensure((int)wantW, (int)wantH, (int)wantFps,
                out bool added, out bool reloadOk, out string ensureDetail);
            LastModeEnsureNote = $"补模式 {wantW}×{wantH}@{wantFps}：文件已加={added} 驱动重启={reloadOk}｜{ensureDetail}";
            Log.Info($"[补档] {LastModeEnsureNote}");

            if (ensured)
            {
                long pollStart = Environment.TickCount64;
                while (Environment.TickCount64 - pollStart < 5000)
                {
                    entries.Clear();
                    devModes.Clear();
                    modeTable = ReadModeTable(deviceName, entries, devModes);
                    if (ModeTableHas(entries, (int)wantW, (int)wantH)) { hasTarget = true; break; }
                    Thread.Sleep(400);
                }

                LastModeExisted = hasTarget;
                LastModeTableSummary = $"{deviceName} 共 {modeTable.Count} 档，含目标档 {wantW}×{wantH}={(hasTarget ? "是" : "否")}（补档后）";
                Log.Info($"[模式表] {LastModeTableSummary}");
                if (!hasTarget)
                {
                    Log.Error($"[补档] FAIL：模式已写进配置但驱动模式表里仍然没有 {wantW}×{wantH}"
                              + "（驱动没重载？vdd_settings.xml 需要管理员权限写 + 重启设备实例）");
                }
            }
            else
            {
                Log.Error($"[补档] FAIL：{ensureDetail}");
            }
        }
        else if (wantFps > 0 && !entries.Any(e => e.Width == (int)wantW && e.Height == (int)wantH && e.Hz == (int)wantFps))
        {
            // 尺寸在、刷新率不在：典型是 vdd_settings.xml 每个 resolution 写死 60Hz。
            // 先走 VddProvisioner 补三元组并重启驱动，再以读回模式表为准选档；拿不到才降级并如实上报。
            LastModeEnsureNote = $"补刷新率 {wantW}×{wantH}@{wantFps}Hz：模式表缺少该刷新率";
            Log.Info($"[补档] {LastModeEnsureNote}");
            bool ensuredHz = VddProvisioner.EnsureMode((int)wantW, (int)wantH, (int)wantFps, out string ensureDetail);
            Log.Info($"[补档] {LastModeEnsureNote} → 读回结果={(ensuredHz ? "可用" : "不可用")}｜{ensureDetail}");
            if (ensuredHz)
            {
                var vddAfter = FindVirtual(Enumerate());
                if (vddAfter != null && !string.IsNullOrEmpty(vddAfter.DeviceName)) deviceName = vddAfter.DeviceName;
                entries.Clear();
                devModes.Clear();
                modeTable = ReadModeTable(deviceName, entries, devModes);
                if (ModeTableHas(entries, (int)wantW, (int)wantH)) hasTarget = true;
            }
        }

        // 选档：有目标档就精确套；没有就只允许同宽高比的可用档（面积不大于请求），
        // 绝不再出现"请求 3440×1440、实际 2560×1600 这种比例也变了"的静默拉扁。
        ModePick pick = hasTarget
            ? VirtualModeLadder.Pick((int)wantW, (int)wantH, (int)wantFps, entries)
            : VirtualModeLadder.PickSameAspect((int)wantW, (int)wantH, (int)wantFps, entries);

        if (pick.Degraded)
        {
            Log.Warn($"[降级] {deviceName} 请求 {wantW}×{wantH}@{wantFps} → 降级链 {pick.Chain}，"
                     + $"实际 {pick.Width}×{pick.Height}@{pick.Hz}：{pick.Reason}（物理屏保持关闭，不回滚）");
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

        if (chosen == null)
        {
            // 连"可用档"都没拿到（模式表为空）：只能用当前 DEVMODE 改宽高，成功与否由读回判定
            Log.Warn($"[切档] 模式表里没有 {pick.Width}×{pick.Height} 的 DEVMODE 条目，用当前条目改宽高提交");
        }

        var target = chosen ?? current;
        target.dmPositionX = 0;
        target.dmPositionY = 0;
        target.dmFields |= DM_POSITION;
        target.dmPelsWidth = (uint)pick.Width;
        target.dmPelsHeight = (uint)pick.Height;
        if (pick.Hz > 0) target.dmDisplayFrequency = (uint)pick.Hz;

        // 一次提交 + 读回校验（宽高与刷新率都比）；读回不对就重试一次（有些驱动第一次提交只落"待生效"）
        int rc = SubmitAndVerify(deviceName, ref target, out int rbW, out int rbH, out int rbHz);
        if (rc != 0 || rbW != pick.Width || rbH != pick.Height
            || (pick.Hz > 0 && rbHz > 0 && rbHz != pick.Hz))
        {
            Log.Warn($"[切档] 首次提交未落下：rc={rc} 读回={rbW}×{rbH}@{rbHz}（目标 {pick.Width}×{pick.Height}@{pick.Hz}），重试一次");
            rc = SubmitAndVerify(deviceName, ref target, out rbW, out rbH, out rbHz);
        }

        LastSubmitRc = rc;
        LastModeReadback = rbW > 0 ? $"{rbW}×{rbH}@{rbHz}" : "读回失败";
        LastModeWidth = rbW > 0 ? rbW : (int)target.dmPelsWidth;
        LastModeHeight = rbH > 0 ? rbH : (int)target.dmPelsHeight;
        LastModeHz = rbHz > 0 ? rbHz : (int)target.dmDisplayFrequency;

        bool exactNow = rc == 0 && LastModeWidth == (int)wantW && LastModeHeight == (int)wantH;
        bool hzDowngraded = wantFps > 0 && LastModeHz > 0 && LastModeHz != (int)wantFps;
        LastModeDegraded = rc == 0 && (!exactNow || pick.Degraded || hzDowngraded);

        if (!exactNow)
        {
            LastModeNote = pick.Degraded
                ? $"请求 {wantW}×{wantH} 未落下，退到同比例最近档 {LastModeWidth}×{LastModeHeight}（{pick.Reason}）"
                : $"提交 rc={rc}，读回 {LastModeReadback}，与请求 {wantW}×{wantH} 不符";
        }
        else if (LastModeDegraded)
        {
            string why = pick.Reason.Length > 0 ? pick.Reason : "驱动未提供请求的刷新率";
            LastModeNote = $"已降级到 {LastModeWidth}×{LastModeHeight}@{LastModeHz}Hz（请求 {wantW}×{wantH}@{wantFps}Hz：{why}）";
        }
        else
        {
            LastModeNote = string.Empty;
        }

        Log.Info($"[切档] 请求 {wantW}×{wantH}@{wantFps} → 模式存在={(LastModeExisted ? "是" : "否")} → "
                 + $"设模式 rc={rc} → 读回 {LastModeReadback} → 结果={(exactNow ? (LastModeDegraded ? "成功（刷新率降级）" : "成功") : "FAIL：" + LastModeNote)}");
        return rc == 0;
    }

    /// <summary>读驱动模式表（宽高/刷新率清单 + 原始 DEVMODE 表）。</summary>
    private static List<string> ReadModeTable(string deviceName, List<DisplayModeEntry> entries, List<DEVMODE> raw)
    {
        var table = new List<string>();
        for (int i = 0; i < 400; i++)
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(deviceName, i, ref dm)) break;
            table.Add($"{dm.dmPelsWidth}×{dm.dmPelsHeight}@{dm.dmDisplayFrequency}");
            entries.Add(new DisplayModeEntry((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency));
            raw.Add(dm);
        }

        return table;
    }

    private static bool ModeTableHas(List<DisplayModeEntry> entries, int w, int h)
    {
        foreach (var e in entries)
        {
            if (e.Width == w && e.Height == h) return true;
        }

        return false;
    }

    /// <summary>提交一次并读回当前模式，返回 Win32 rc 与读回宽高/刷新率。</summary>
    private static int SubmitAndVerify(string deviceName, ref DEVMODE target, out int aw, out int ah, out int hz)
    {
        int rc = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY, IntPtr.Zero);
        if (rc != 0)
        {
            // 有些驱动不接受单独 SET_PRIMARY，退回只套模式
            rc = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        }

        bool got = TryGetCurrentMode(deviceName, out aw, out ah, out hz);
        if (!got)
        {
            aw = 0;
            ah = 0;
            hz = 0;
        }

        return rc;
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

    /// <summary>最近一次模式表判定的一句话摘要（档数 + 是否含目标档），供会话排障日志原样落盘。</summary>
    public static string LastModeTableSummary { get; private set; } = string.Empty;

    /// <summary>最近一次拓扑/模式提交的 Win32 返回码（rc=0 才是真的提交成功）。</summary>
    public static int LastSubmitRc { get; private set; }

    /// <summary>最近一次切档前，目标档是否已在驱动模式表里（是=没补档，否=走了补档路径）。</summary>
    public static bool LastModeExisted { get; private set; }

    /// <summary>最近一次切档后 EnumDisplaySettings 读回来的实际模式（"W×H" 或 "读回失败"）。</summary>
    public static string LastModeReadback { get; private set; } = string.Empty;

    /// <summary>补模式（写 XML + 重启驱动）的过程摘要，写进会话日志给用户 grep。</summary>
    public static string LastModeEnsureNote { get; private set; } = string.Empty;

    /// <summary>读当前模式宽高（只比宽高：频率由 ApplyMode 的阶梯自己兜底）。</summary>
    private static bool TryGetCurrentMode(string deviceName, out int width, out int height)
        => TryGetCurrentMode(deviceName, out width, out height, out _);

    /// <summary>读当前模式宽高与刷新率；读不到返回 false。</summary>
    private static bool TryGetCurrentMode(string deviceName, out int width, out int height, out int hz)
    {
        width = 0;
        height = 0;
        hz = 0;
        var cur = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref cur)) return false;
        width = (int)cur.dmPelsWidth;
        height = (int)cur.dmPelsHeight;
        hz = (int)cur.dmDisplayFrequency;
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
        Display? bestAttached = null;
        Display? bestDetached = null;
        int bestAttachedNo = -1;
        int bestDetachedNo = -1;
        foreach (var d in all)
        {
            if (!VirtualScreenMatcher.IsVirtual(d.DeviceId, d.DeviceString)) continue;
            int no = DisplayNumber(d.DeviceName);
            if (d.Attached)
            {
                if (no >= bestAttachedNo) { bestAttached = d; bestAttachedNo = no; }
            }
            else if (no >= bestDetachedNo)
            {
                bestDetached = d;
                bestDetachedNo = no;
            }
        }

        // 换模式后旧节点可能还会残留一小段时间（同为 ATTACHED），系统新分到的 \\.\DISPLAYxx
        // 编号更大；优先取编号最大的，避免拿到已失效旧名后 EnumDisplaySettings 卡 7 秒才失败。
        return bestAttached ?? bestDetached;
    }

    private static int DisplayNumber(string? deviceName)
    {
        if (string.IsNullOrEmpty(deviceName)) return 0;
        int i = deviceName!.Length;
        while (i > 0 && char.IsDigit(deviceName[i - 1])) i--;
        return int.TryParse(deviceName.AsSpan(i), out int n) ? n : 0;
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