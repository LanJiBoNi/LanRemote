using LanRemote.Agent.Capture;
using LanRemote.Shared;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 自建虚拟屏（MTT VDD，PnP ROOT\DISPLAY\0005 / 显示器 MTT1337）的模式表自愈。
///
/// 2026-12-16 现场真因（用户在 MENGYAN 上逐行定位）：
/// C:\VirtualDisplayDriver\vdd_settings.xml 的 &lt;global&gt; 明明列了 60/90/120/144/165/240，
/// 但每个 &lt;resolution&gt; 里又硬写了 &lt;refresh_rate&gt;60&lt;/refresh_rate&gt;（是后来加
/// 3440×1440 / 3840×1600 / 5120×2880 / 7680×4320 四档时连带写死的），
/// 把全局高刷表整个覆盖掉 → 虚拟屏对外只报 60Hz → "请求 120fps 只能到 60"。
///
/// 这里的职责边界（不做"猜"，只做可读回验证的事）：
///   1) 校验配置里目标 (宽,高,刷新率) 三元组是否声明，缺就补一条同宽高的 &lt;resolution&gt;；
///   2) 用 SYSTEM 权限重启 PnP 设备让驱动重新载入模式表（Agent 是 LocalSystem，不需要 UAC）；
///   3) <b>读回</b> EnumDisplaySettings 的模式表，以读回值为准给出"120 可用=是/否"，失败写明原因。
/// </summary>
public static class VddProvisioner
{
    private const int PollTimes = 8;
    private const int PollIntervalMs = 700;

    /// <summary>设备重启最小间隔：反复重启会让用户屏幕反复闪黑，所以最多 5 分钟一次。</summary>
    private static readonly TimeSpan MinReloadGap = TimeSpan.FromMinutes(5);
    private static DateTime _lastReloadUtc = DateTime.MinValue;
    private static readonly object ReloadGate = new();

    /// <summary>设备实例（日志口径用；env LR_VDD_INSTANCE 可覆盖）。</summary>
    public static string InstanceId =>
        Environment.GetEnvironmentVariable("LR_VDD_INSTANCE") is { Length: > 0 } s ? s : @"ROOT\DISPLAY\0005";

    /// <summary>常备高刷档（请求超过物理屏刷新率时才用得上，所以 120/144 必须常在）。</summary>
    public static readonly (int W, int H, int Hz)[] Common =
    {
        (2560, 1600, 120), (2560, 1600, 144),
        (1920, 1080, 120), (1920, 1080, 144),
    };

    /// <summary>被保护的虚拟屏（本软件的抓屏目标）。任何"摘虚拟屏"的路径都要先问它。</summary>
    private static volatile string? _protected;
    private static readonly object _protectGate = new();

    /// <summary>标记/查询抓屏目标虚拟屏。传 null 表示清除。</summary>
    public static void SetProtected(string? deviceName)
    {
        lock (_protectGate) _protected = deviceName;
    }

    /// <summary>这块屏是不是"我们自己的、正在当抓屏目标"的虚拟屏（白名单）。</summary>
    public static bool IsProtectedVdd(string deviceName)
    {
        string? p;
        lock (_protectGate) p = _protected;
        if (!string.IsNullOrEmpty(p) && string.Equals(p, deviceName, StringComparison.OrdinalIgnoreCase)) return true;

        // 没显式登记时，按"我们自己的 VDD 一律保护"兜底——宁可少摘一次，不可把抓屏目标摘废
        var own = FindOwnVdd() ?? FindOwnVdd(includeDetached: true);
        return own != null && string.Equals(own.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>找我们这块虚拟屏（虚拟驱动 + MTT/VD 描述）。detached=false 时只找已挂桌面的。</summary>
    public static DisplayTarget? FindOwnVdd(bool includeDetached = false)
    {
        foreach (var t in DisplayDevices.Enumerate(includeDetached))
        {
            if (!t.Virtual) continue;
            string both = ($"{t.Adapter} {t.MonitorId}").ToLowerInvariant();
            if (both.Contains("mtt") || both.Contains("virtual display driver") || both.Contains("vdd")) return t;
        }

        return null;
    }

    /// <summary>
    /// 确保 targetWidth×targetHeight 在 targetHz 档可用（配置 → 重启 → 读回）。
    /// 返回 true 仅当模式表<b>读回</b>里真的出现该档；detail 里带读回清单，日志原样落盘。
    /// </summary>
    public static bool EnsureMode(int targetWidth, int targetHeight, int targetHz, out string detail)
    {
        var sb = new System.Text.StringBuilder();
        int w = targetWidth & ~1, h = targetHeight & ~1;
        int hz = targetHz <= 0 ? 60 : targetHz;

        // ① 配置层：三元组判定，缺就补（不再"只看宽高"）
        bool anyAdded = false;
        foreach (var (modeW, modeH) in new[] { (w, h), (1920, 1080) })
        {
            foreach (var useHz in new[] { hz, 120, 144 }.Distinct())
            {
                if (useHz > 240) continue;
                bool ok = VddModeSource.EnsureExact(modeW, modeH, useHz, out bool added, out _, out string addDetail);
                anyAdded |= added;
                sb.Append($"cfg {modeW}×{modeH}@{useHz} → {(ok ? "在表内" : "失败")}{(added ? "(已补)" : string.Empty)} {addDetail}; ");
                if (!ok) break;
            }
        }

        // ② 驱动层：改过配置才需要重启；重启后必须靠读回确认，不能看 exit=0 就宣布成功。
        //    重启按 5 分钟限频——反复重启会让用户屏幕反复闪黑。
        if (anyAdded)
        {
            bool reloadOk;
            string reloadDetail;
            lock (ReloadGate)
            {
                var gap = DateTime.UtcNow - _lastReloadUtc;
                if (gap < MinReloadGap)
                {
                    reloadOk = false;
                    reloadDetail = $"跳过（{(int)gap.TotalSeconds}s 前刚重启过，限频 {MinReloadGap.TotalMinutes} 分钟）";
                }
                else
                {
                    reloadOk = VddModeSource.ReloadDriver(out reloadDetail);
                    _lastReloadUtc = DateTime.UtcNow;
                }
            }

            Log.Info($"[虚拟屏] 重启设备 设备={InstanceId} 结果={(reloadOk ? "OK" : "失败")} 原因={reloadDetail}");
            sb.Append($"reload → {(reloadOk ? "OK" : "SKIP/FAIL")} {reloadDetail}; ");
            if (!reloadOk && reloadDetail.StartsWith("跳过", StringComparison.Ordinal))
            {
                // 限频跳过不致命：继续往下读回，读回里有目标档就照样算成功
            }
            else if (!reloadOk)
            {
                detail = sb.ToString();
                Log.Warn($"[虚拟屏] 设备={InstanceId} 请求={w}x{h}@{hz} 结果=失败 原因=设备重启被拒 {detail}");
                return false;
            }
        }

        // ③ 读回层：先看它挂没挂桌面；没挂就先按"扩展"把它接到拓扑里（不动主屏），再读
        var vdd = FindOwnVdd();
        if (vdd is null)
        {
            var detached = FindOwnVdd(includeDetached: true);
            if (detached is not null && !detached.Arrived)
            {
                // targetAvailable=0：驱动没把 monitor 上报给系统，任何 SetDisplayConfig 都会被拒——
                // 这时候挨个试提交形态纯属浪费（2026-12-16：四种提交形态全 FAIL）。
                // 唯一有效的动作是重启设备逼它重新 arrival，然后再接拓扑。
                Log.Warn($"[虚拟屏] targetAvailable=0 判定=未arrival 动作=重启设备 设备={InstanceId}");
                lock (ReloadGate)
                {
                    var gap = DateTime.UtcNow - _lastReloadUtc;
                    if (gap >= MinReloadGap)
                    {
                        bool r = VddModeSource.ReloadDriver(out string rd);
                        _lastReloadUtc = DateTime.UtcNow;
                        Log.Info($"[虚拟屏] 重启设备 设备={InstanceId} 结果={(r ? "OK" : "失败")} 原因=target 未arrival {rd}");
                        Thread.Sleep(2000);
                    }
                    else
                    {
                        Log.Info($"[虚拟屏] 跳过重启（{(int)gap.TotalSeconds}s 前刚重启过，限频 {MinReloadGap.TotalMinutes} 分钟）");
                    }
                }

                detached = FindOwnVdd(includeDetached: true);
                if (detached is null || !detached.Arrived)
                {
                    detail = sb + $"targetAvailable=0 重启后仍为 0（目标={detached?.DeviceName ?? "未枚举到"}）";
                    Log.Warn($"[虚拟屏] 设备={InstanceId} 请求={w}x{h}@{hz} 结果=失败 原因=驱动未上报显示器");
                    return false;
                }

                Log.Info($"[虚拟屏] 重启后 target 已 arrival（{detached.DeviceName} StateFlags=0x{detached.StateFlags:X}）→ 接拓扑");
            }

            Log.Info($"[虚拟屏] 自建虚拟屏没挂在桌面：{(detached is null ? "设备列表里也没有" : $"设备在（{detached.DeviceName} {detached.Adapter}），先接进拓扑")}");
            DisplayTopology.ExtendAll();
            Thread.Sleep(800);
            if (detached is not null)
            {
                bool act = DisplayTopology.ActivateVirtual(detached.DeviceName, w, h, out string actDetail);
                Log.Info($"[虚拟屏] 把虚拟屏接进拓扑 → {(act ? "OK" : "FAIL")} {actDetail}");
            }

            for (int i = 0; i < 6 && vdd is null; i++)
            {
                Thread.Sleep(500);
                vdd = FindOwnVdd();
            }
        }

        // ③-bis 自愈：首轮接拓扑仍挂不上（设备已 arrival，但 CCD 路径条目缺失，ActivateVirtual 被 87/无 path 拒绝）时，
        // 重枚举一次 PnP 设备逼驱动重新上报 monitor 与 CCD 路径，再把它接进拓扑重试一轮。
        // 沿用 5 分钟限频与 ReloadGate；只重试一轮，避免反复重启让屏幕闪黑。
        if (vdd is null)
        {
            bool reloaded;
            string reloadDetail;
            lock (ReloadGate)
            {
                var gap = DateTime.UtcNow - _lastReloadUtc;
                if (gap < MinReloadGap)
                {
                    reloaded = false;
                    reloadDetail = $"跳过（{(int)gap.TotalSeconds}s 前刚重启过，限频 {MinReloadGap.TotalMinutes} 分钟）";
                }
                else
                {
                    reloaded = VddModeSource.ReloadDriver(out reloadDetail);
                    _lastReloadUtc = DateTime.UtcNow;
                }
            }
            Log.Warn($"[虚拟屏] 首轮接拓扑未挂上 → 重枚举设备 设备={InstanceId} 结果={(reloaded ? "OK" : "失败")} 原因={reloadDetail}");
            if (reloaded) Thread.Sleep(2000);

            var reattach = FindOwnVdd(includeDetached: true);
            DisplayTopology.ExtendAll();
            Thread.Sleep(800);
            if (reattach is not null)
            {
                bool act = DisplayTopology.ActivateVirtual(reattach.DeviceName, w, h, out string actDetail);
                Log.Info($"[虚拟屏] 重枚举后再接拓扑 → {(act ? "OK" : "FAIL")} {actDetail}");
            }

            for (int i = 0; i < 6 && vdd is null; i++)
            {
                Thread.Sleep(500);
                vdd = FindOwnVdd();
            }
        }

        if (vdd is null)
        {
            detail = sb + "读回失败：自建虚拟屏没在桌面上（接拓扑后仍未出现）";
            Log.Warn($"[虚拟屏] 设备={InstanceId} 请求={w}x{h}@{hz} 结果=失败 原因=虚拟屏未挂桌面 {detail}");
            return false;
        }

        var modes = DisplayDevices.Modes(vdd.DeviceName);
        sb.Append($"读回 {vdd.DeviceName}（{vdd.Adapter}）共 {modes.Count} 条：");
        var forTarget = modes.Where(m => m.W == w && m.H == h).Select(m => m.Hz).Distinct().OrderBy(x => x).ToList();
        sb.Append($"{w}×{h} → {(forTarget.Count == 0 ? "无" : string.Join('/', forTarget) + "Hz")}; ");

        bool ok2 = forTarget.Contains(hz);
        if (!ok2)
        {
            // 配置里声明了、驱动却没给出该档 → 典型是"文件改过、驱动还拿着旧模式表"。
            // 补一次设备重启（同样 5 分钟限频）再重读，不能只信配置文件。
            lock (ReloadGate)
            {
                var gap = DateTime.UtcNow - _lastReloadUtc;
                if (gap >= MinReloadGap)
                {
                    bool r = VddModeSource.ReloadDriver(out string rd);
                    _lastReloadUtc = DateTime.UtcNow;
                    Log.Info($"[虚拟屏] 重启设备 设备={InstanceId} 结果={(r ? "OK" : "失败")} 原因=配置已声明 {w}x{h}@{hz} 但读回缺档；{rd}");
                    Thread.Sleep(1500);
                    modes = DisplayDevices.Modes(vdd.DeviceName);
                    forTarget = modes.Where(m => m.W == w && m.H == h).Select(m => m.Hz).Distinct().OrderBy(x => x).ToList();
                    ok2 = forTarget.Contains(hz);
                }
                else
                {
                    Log.Info($"[虚拟屏] 跳过重启（{(int)gap.TotalSeconds}s 前刚重启过，限频 {MinReloadGap.TotalMinutes} 分钟）");
                }
            }
        }

        if (!ok2)
        {
            // 再给驱动一点时间（部分 VDD 版本重启后要 1~2 秒才把模式表挂满）
            for (int i = 0; i < PollTimes && !ok2; i++)
            {
                Thread.Sleep(PollIntervalMs);
                modes = DisplayDevices.Modes(vdd.DeviceName);
                forTarget = modes.Where(m => m.W == w && m.H == h).Select(m => m.Hz).Distinct().OrderBy(x => x).ToList();
                ok2 = forTarget.Contains(hz);
            }

            sb.Append($"重试后 {w}×{h} → {(forTarget.Count == 0 ? "无" : string.Join('/', forTarget) + "Hz")}; ");
        }

        sb.Append(ok2
            ? $"结论：{w}×{h}@{hz}Hz 可用=是"
            : $"结论：{w}×{h}@{hz}Hz 可用=否（模式表缺档，配置已声明但驱动没给出该模式）");

        // 收口回执（固定格式，验收直接 grep 这一行）
        var allHz = modes.Where(m => m.W == w && m.H == h).Select(m => m.Hz).Distinct().OrderBy(x => x).ToList();
        string avail = allHz.Count == 0 ? "无" : string.Join(',', allHz);
        string current = DisplayDevices.Find(vdd.DeviceName)?.CurrentHz is int curHz && curHz > 0 ? curHz.ToString() : "未知";
        if (ok2)
        {
            Log.Info($"[虚拟屏] 设备={InstanceId} 请求={w}x{h}@{hz} 读回={w}x{h}@{current}Hz 可用Hz={avail} 结果=成功 抓屏设备=自建虚拟屏(MttVDD/MTT1337) 类型=虚拟屏");
        }
        else
        {
            detail = sb.ToString();
            Log.Warn($"[虚拟屏] 设备={InstanceId} 请求={w}x{h}@{hz} 读回={w}x{h}@{current}Hz 可用Hz={avail} 结果=失败 原因=模式表缺档 {detail}");
        }

        detail = sb.ToString();
        return ok2;
    }

    /// <summary>启动时把常备高刷档过一遍（幂等：都在表里就只读回、不重启、不改文件）。</summary>
    public static void EnsureBootModes()
    {
        try
        {
            // 启动只校验"这台机器的目标尺寸 @120"和 1080p@120，减少改动与重启机会
            EnsureMode(2560, 1600, 120, out _);
            EnsureMode(1920, 1080, 120, out _);
        }
        catch (Exception ex)
        {
            Log.Warn($"[VDD] 启动模式表校验异常：{ex.Message}");
        }
    }
}
