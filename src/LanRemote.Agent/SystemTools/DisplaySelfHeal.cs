using System.Text;
using System.Text.Json;
using LanRemote.Agent.Capture;
using LanRemote.Shared;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 显示拓扑的"断电/强杀兜底"：持久状态 + 启动自愈 + 急救入口（--restore-display）。
///
/// 2026-12-18 现场（MENGYAN 强制关机后重启，用户走到机器前是一整块黑屏）：
///   桌面留在上一轮的虚拟屏上，一块物理屏都没挂进活动拓扑；而 agent.log 里自愈被自己的白名单挡死：
///     [虚拟屏] 拒绝摘虚拟屏 \\.\DISPLAY36：它是本软件的抓屏目标（白名单保护）
///     启动自检：拒绝摘虚拟屏 \\.\DISPLAY36：它是本软件的抓屏目标（白名单保护）
///   白名单本意是"别把正在跑的抓屏目标摘掉"（MTT VDD 摘一次可能废到重启），
///   但异常退出后的残留状态与它完全同形，只能靠"物理屏在不在活动拓扑里"来区分。
///
/// 三层兜底（缺一不可）：
///   1) 进虚拟屏前把原拓扑快照 + "进行中"标记写盘（display-state.json），正常退出删除；
///      启动时只要标记残留（断电、强杀、蓝屏都会留下），先还原再进业务；
///   2) 标记文件丢了也不怕：启动时发现"一块物理屏都不在活动拓扑"，同样强制还原；
///   3) 进程根本起不来时，用户可手动跑 LanRemote.Agent.exe --restore-display，
///      guard.ps1 在拉起服务前也会先跑一次（不连控制端、不读配置）。
/// </summary>
public static class DisplaySelfHeal
{
    private const string StateFileName = "display-state.json";

    /// <summary>
    /// "需重建抓屏"标志文件。急救/启动自愈成功后写一份，正在跑的会话或下一次建流读到就先重建抓屏。
    ///
    /// 为什么需要：2026-12-18 现场，拓扑被急救改回来之后，会话还在用"崩溃前那套抓屏后端"，
    /// DXGI/GDI 都拿不到合成画面 → 客户端收包 0、`2500ms 内无真 IDR` 无限重建。
    /// 拓扑动了却没人通知采集层"你脚下的地换了"，就会一直卡在坏后台上。
    /// </summary>
    private const string RebuildFlagFileName = "display-rebuild.flag";

    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
    };

    /// <summary>标记文件路径：E:\Agent\display-state.json（跟随 exe 目录，服务与手工运行同一份）。</summary>
    public static string StatePath => Path.Combine(AppContext.BaseDirectory, StateFileName);

    /// <summary>一块屏的快照（够还原用：名字、位置、尺寸、刷新率、是不是主屏、是不是虚拟屏）。</summary>
    public sealed class DisplaySnap
    {
        public string Name { get; set; } = string.Empty;
        public bool Virtual { get; set; }
        public bool Primary { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Hz { get; set; }
        public int X { get; set; }
        public int Y { get; set; }

        public override string ToString() => $"{Name} {Width}×{Height}@{Hz}@({X},{Y}){((Primary ? " 主屏" : string.Empty))}{((Virtual ? " 虚拟" : string.Empty))}";
    }

    /// <summary>磁盘上的"进行中"标记。</summary>
    public sealed class State
    {
        public string Phase { get; set; } = "entering";
        public string StartedAt { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public int Pid { get; set; }
        public string? VirtualDevice { get; set; }
        public string? PhysicalDevice { get; set; }
        public List<DisplaySnap> Displays { get; set; } = new();
    }

    public static State? ReadMarker()
    {
        try
        {
            string path = StatePath;
            if (!File.Exists(path)) return null;
            var st = JsonSerializer.Deserialize<State>(File.ReadAllText(path), JsonOpts);
            return st;
        }
        catch (Exception ex)
        {
            // 文件写坏（断电正好卡在写一半）也算"残留"：返回一个空壳标记，让启动自愈照常跑。
            Log.Warn($"[自愈] 标记文件读取失败（按残留处理）：{ex.Message}");
            return new State { Phase = "corrupt", Reason = "标记文件不可解析" };
        }
    }

    /// <summary>进虚拟屏/超级屏之前调用：留一份原拓扑快照 + 进行中标记。失败只记日志，绝不拦住切档。</summary>
    public static void WriteMarker(string reason, string? virtualDevice)
    {
        try
        {
            var displays = new List<DisplaySnap>();
            foreach (var m in Monitors.Enumerate())
            {
                displays.Add(new DisplaySnap
                {
                    Name = m.Name,
                    Virtual = m.Virtual,
                    Primary = m.Primary,
                    Width = m.Width,
                    Height = m.Height,
                    Hz = m.Hz,
                    X = m.X,
                    Y = m.Y,
                });
            }

            DisplaySnap? physical = displays.Find(d => !d.Virtual && !string.IsNullOrEmpty(d.Name))
                                    ?? displays.Find(d => !d.Virtual);

            var st = new State
            {
                Phase = "entering",
                StartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Reason = reason,
                Pid = Environment.ProcessId,
                VirtualDevice = virtualDevice,
                PhysicalDevice = physical?.Name,
                Displays = displays,
            };

            string json = JsonSerializer.Serialize(st, JsonOpts);
            string path = StatePath;
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);

            // 先写临时文件再替换：断电卡在写一半时，留下的要么是旧标记、要么是新标记，
            // 绝不会是半截 JSON 被后面当成"没有标记"而跳过自愈。
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);

            Log.Info($"[自愈] 已写盘拓扑快照（{reason}，物理屏={physical?.ToString() ?? "无"}，虚拟屏={virtualDevice ?? "-"}，共 {displays.Count} 块）：{path}");
        }
        catch (Exception ex)
        {
            Log.Warn($"[自愈] 写盘拓扑快照失败（不影响切档）：{ex.Message}");
        }
    }

    /// <summary>正常收尾后调用：删掉进行中标记，下次启动就不会误判成"上次没正常退出"。</summary>
    public static void ClearMarker(string why)
    {
        try
        {
            string path = StatePath;
            if (!File.Exists(path)) return;
            File.Delete(path);
            Log.Info($"[自愈] 已清除拓扑快照标记（{why}）");
        }
        catch (Exception ex)
        {
            Log.Warn($"[自愈] 清除拓扑快照标记失败：{ex.Message}");
        }
    }

    /// <summary>"需重建抓屏"标志路径（跟随 exe 目录，服务/手工运行/急救进程共用一份）。</summary>
    public static string RebuildFlagPath => Path.Combine(AppContext.BaseDirectory, RebuildFlagFileName);

    /// <summary>拓扑被自愈改过之后调用：留下"需重建抓屏"标志，等会话或下一次建流消费。</summary>
    public static void RequestCaptureRebuild(string reason)
    {
        try
        {
            File.WriteAllText(RebuildFlagPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}|{reason}|pid={Environment.ProcessId}");
            Log.Warn($"[自愈] 已置「需重建抓屏」标志（{reason}）：{RebuildFlagPath}");
        }
        catch (Exception ex)
        {
            Log.Warn($"[自愈] 置「需重建抓屏」标志失败（不影响拓扑恢复）：{ex.Message}");
        }
    }

    /// <summary>
    /// 消费"需重建抓屏"标志：返回 true 表示本次建流必须重建抓屏后端（并已把标志删掉）。
    /// 只读不删用于日志展示，见 <see cref="PeekCaptureRebuild"/>。
    /// </summary>
    public static bool ConsumeCaptureRebuild(out string reason)
    {
        reason = string.Empty;
        try
        {
            string path = RebuildFlagPath;
            if (!File.Exists(path)) return false;
            reason = File.ReadAllText(path).Trim();
            File.Delete(path);
            Log.Warn($"[自愈] 消费「需重建抓屏」标志 → 本次强制重建抓屏后端（{reason}）");
            return true;
        }
        catch (Exception ex)
        {
            reason = $"读取失败：{ex.Message}";
            Log.Warn($"[自愈] 消费「需重建抓屏」标志失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>"需重建抓屏"标志在不在（只读，不删；供正在跑的会话轮询）。</summary>
    public static bool CaptureRebuildPending()
    {
        try
        {
            return File.Exists(RebuildFlagPath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>桌面上还挂着虚拟屏/远程屏吗（摘不摘虚拟屏的唯一判据之一）。</summary>
    private static bool AnyVirtual(List<MonitorInfo> all, out string desc)
    {
        var names = new List<string>();
        foreach (var m in all)
        {
            bool named = !string.IsNullOrEmpty(VirtualScreen.VirtualDeviceName)
                         && string.Equals(m.Name, VirtualScreen.VirtualDeviceName, StringComparison.OrdinalIgnoreCase);
            if (m.Virtual || named) names.Add(m.ToString());
        }

        desc = names.Count == 0 ? "无" : string.Join("、", names);
        return names.Count > 0;
    }

    /// <summary>取桌面上第一块物理屏（非虚拟屏）；没有则返回 null。</summary>
    private static MonitorInfo? PickPhysical(List<MonitorInfo>? all = null)
    {
        all ??= Monitors.Enumerate();
        foreach (var m in all)
        {
            if (m.Virtual) continue;
            if (string.IsNullOrEmpty(m.Name)) continue;
            return m;
        }

        return null;
    }

    private static string Describe(List<MonitorInfo> all)
    {
        if (all.Count == 0) return "枚举为空";
        return string.Join("、", all.ConvertAll(m => m.ToString()));
    }

    /// <summary>只读读取某块屏的实时缩放百分比（如 "150%"）；读不到返回空串。绝不写回。</summary>
    private static string ReadScale(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return string.Empty;
        try
        {
            int pct = DpiReading.PercentOf(deviceName);
            return pct > 0 ? $"{pct}%" : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 启动自愈：标记残留 或 "一块物理屏都不在活动拓扑" 时，把物理屏挂回来、虚拟屏摘掉。
    /// 返回 true 表示这次真的做了修复。调用点：AgentEntry.RunAgent（进程启动第一件事）、
    /// AgentSession 启动自检、--restore-display 急救入口共用同一条实现。
    /// </summary>
    public static bool RecoverOnStartup(out string detail)
    {
        detail = string.Empty;
        var before = Monitors.Enumerate();
        MonitorInfo? physicalNow = PickPhysical(before);
        State? marker = ReadMarker();

        if (marker is null && physicalNow is not null)
        {
            detail = $"启动自愈：无残留标记，物理屏在活动拓扑（{Describe(before)}）";
            return false;
        }

        if (marker is not null)
        {
            Log.Warn($"[自愈] 上次未正常收尾（phase={marker.Phase}，原因={marker.Reason}，开始于 {marker.StartedAt}，"
                     + $"pid={marker.Pid}，虚拟屏={marker.VirtualDevice ?? "-"}，物理屏={marker.PhysicalDevice ?? "-"}；"
                     + $"标记时的桌面：{string.Join("、", marker.Displays.ConvertAll(d => d.ToString()))}）");
        }
        else
        {
            Log.Warn($"[自愈] 没有残留标记，但桌面上没有任何物理屏（标记可能丢失/首次升级），按残留处理：{Describe(before)}");
        }

        bool ok = ForceRestorePhysical(out string heal);
        detail = string.IsNullOrEmpty(detail) ? heal : detail;
        if (ok)
        {
            ClearMarker("启动自愈已完成");
            // 拓扑被改过 → 通知采集层"脚下的地换了"。启动时本来就是新建流，这里主要是给
            // "--update 热重启"/会话仍在跑的边角情况兜底（见 ConsumeCaptureRebuild）。
            RequestCaptureRebuild("启动自愈动过拓扑");
        }
        else
        {
            Log.Warn("[自愈] 本次没能恢复物理屏，标记保留，下次启动或 --restore-display 会再试");
        }

        return ok;
    }

    /// <summary>
    /// 核心动作：物理屏挂回 + 物理屏设 (0,0) 主屏 + 虚拟屏摘下。
    ///
    /// 这里是白名单唯一失效的地方——因为判据换成了"物理屏是否在活动拓扑"：
    /// 一块物理屏都没有 = 用户眼前一定是黑的（桌面在看不见的虚拟/远程屏上），
    /// 这时"保住抓屏目标"毫无意义，必须优先把人能看到的那块屏救回来。
    ///
    /// 分级兜底（2026-12-18 现场：用户在黑屏机器前唯一有效的手段是 DisplaySwitch /internal）：
    ///   ① CCD：DisplayTopology.EnsurePhysicalActive（摘活动虚拟输出 + 按 PCI 适配器点亮物理屏）；
    ///   ② 系统级：DisplaySwitch /internal（只留内置/主输出，等价用户手动救回）；
    ///   ③ 系统级：DisplaySwitch /extend + 扩展开，再走一次 ①。
    /// </summary>
    public static bool ForceRestorePhysical(out string detail)
    {
        var steps = new StringBuilder();
        lock (Gate)
        {
            detail = string.Empty;
            var before = Monitors.Enumerate();
            MonitorInfo? physical = PickPhysical(before);
            bool noPhysical = physical is null;

            if (noPhysical)
            {
                Log.Warn($"[自愈] 检测到无物理屏活跃（上次异常退出），开始恢复物理屏；当前桌面：{Describe(before)}");

                // ① CCD 兜底
                if (DisplayTopology.EnsurePhysicalActive(out string ccd))
                {
                    steps.Append($"CCD={ccd}；");
                }
                else
                {
                    steps.Append($"CCD 失败（{ccd}）；");
                }

                physical = PickPhysical();

                // ② 系统级 /internal：等价用户在黑屏现场手动按 Win+P 选"仅电脑屏幕"
                if (physical is null)
                {
                    Log.Warn("[自愈] CCD 没点亮物理屏，改用系统级 DisplaySwitch /internal");
                    if (VirtualScreen.RunDisplaySwitch("/internal"))
                    {
                        Thread.Sleep(1200);
                        physical = PickPhysical();
                        steps.Append($"DisplaySwitch /internal={(physical is null ? "未生效" : "生效")}；");
                    }
                    else
                    {
                        steps.Append("DisplaySwitch /internal 执行失败；");
                    }
                }

                // ③ 系统级 /extend + 扩展开，再走一次 CCD
                if (physical is null)
                {
                    Log.Warn("[自愈] /internal 仍没点亮，改用 DisplaySwitch /extend + CCD");
                    bool ext = VirtualScreen.RunDisplaySwitch("/extend");
                    Thread.Sleep(1200);
                    DisplayTopology.ExtendAll();
                    Thread.Sleep(800);
                    DisplayTopology.EnsurePhysicalActive(out string ccd2);
                    physical = PickPhysical();
                    steps.Append($"DisplaySwitch /extend={ext}，CCD 二次={ccd2}；");
                }

                if (physical is null)
                {
                    detail = $"[自愈] 无物理屏活跃，CCD 与 DisplaySwitch 都没能点亮物理屏（{steps}）；"
                             + "请在黑屏现场手动执行 DisplaySwitch.exe /internal，或检查显示器线缆/输入源";
                    Log.Error(detail);
                    return false;
                }
            }

            // 物理屏设回 (0,0) 主屏：异常退出后主屏常常还挂在虚拟屏上，
            // 只把物理屏挂回来而不还主屏，用户看到的是"任务栏跑到看不见的那块屏去了"。
            if (VirtualScreen.SetPhysicalPrimary(out string prim)) steps.Append(prim + "；");
            else steps.Append($"设主屏失败（{prim}）；");

            // 虚拟屏必须摘掉：没有会话时桌面不该留在看不见的屏上。
            // 这里明确 force=true —— 白名单让位于"没有物理屏活跃"这一事实。
            bool detached = VirtualScreen.DetachVirtualIfAttached(true, out string dv);
            steps.Append($"虚拟屏={(detached ? "已摘除" : "未摘除")}（{dv}）；");

            var after = Monitors.Enumerate();
            var finalPhys = PickPhysical(after);
            bool ok = finalPhys is not null && finalPhys.Primary;

            // DPI 也要核对：2026-12-18 现场同一次恢复，restore-display.log 记的是"缩放175%"、
            // 三十分钟后启动自愈记的是"缩放150%"——拓扑回来了但缩放在两个值之间跳。
            // 自愈只做只读核对并写进同一行，绝不擅自改用户缩放（改 DPI 会把桌面布局全打乱）。
            string dpi = ReadScale(finalPhys?.Name);
            string dpiBefore = ReadScale(physical?.Name);
            bool dpiChanged = !string.IsNullOrEmpty(dpi) && !string.IsNullOrEmpty(dpiBefore) && dpi != dpiBefore;
            if (dpiChanged) Log.Warn($"[自愈] 缩放核对：恢复前 {dpiBefore}，恢复后 {dpi}（不一致，可能残留了虚拟屏那套 DPI；本进程不改用户缩放）");

            // 日志必须说真话：只有"进来时一块物理屏都没有"才算无物理屏活跃。
            // 物理屏本来就在场（急救入口在正常桌面上被手滑跑了一次）时就直说"无需挂回"，
            // 否则这条日志会把用户和排查者带偏（22:07 实机就踩过：物理屏好着，日志却报无物理屏）。
            detail = noPhysical
                ? $"[自愈] 检测到无物理屏活跃（上次异常退出），已恢复物理屏 {finalPhys?.Name ?? "(未找到)"}"
                  + $"（{finalPhys?.Width}×{finalPhys?.Height}@{finalPhys?.Hz}，主屏={(finalPhys?.Primary == true ? "是" : "否")}"
                  + $"{(string.IsNullOrEmpty(dpi) ? "" : $"，缩放{dpi}")}）；"
                  + $"当前桌面：{Describe(after)}｜过程：{steps}"
                : $"[自愈] 物理屏已在活动拓扑（{Describe(before)}），无需挂回；"
                  + $"虚拟屏清理：{steps.ToString().TrimEnd('；')}；当前桌面：{Describe(after)}"
                  + $"{(string.IsNullOrEmpty(dpi) ? "" : $"；缩放={dpi}{(dpiChanged ? $"（恢复前 {dpiBefore}）" : "")}")}";

            if (ok) Log.Ok(detail);
            else Log.Warn(detail);
            return ok;
        }
    }

    /// <summary>
    /// 分级判据（纯函数，供单测钉死策略，勿在别处复写）：
    ///   a = 无物理屏 → 无条件恢复（不看会话）
    ///   b = 物理屏正常 + 有活跃会话 + 虚拟屏挂着 → 跳过
    ///   c = 同上但 --force → 强制
    ///   d = 物理屏正常且没人用 → 只清残留
    /// </summary>
    public static string DecideBranch(bool hasPhysical, bool virtualAttached, int activeControllers, bool force)
    {
        if (!hasPhysical) return "a";
        if (virtualAttached && activeControllers > 0) return force ? "c" : "b";
        return "d";
    }

    /// <summary>
    /// 分级急救（2026-12-18 用户定策）。判据先看「物理屏在不在活动拓扑」，再看会话：
    ///
    ///   a) 物理屏不在活动拓扑 → **无条件恢复**，即使有活跃会话也照摘虚拟屏。
    ///      理由：黑屏时"用户能看见屏"优先级高于"保持某个在线会话"，而那种残留本身就是异常态。
    ///   b) 物理屏已在活动拓扑 + 有活跃会话正在用虚拟屏 → **不摘虚拟屏**，只记一行"跳过"。
    ///      这条正好堵住 2026-12-18 采屏垮掉的路径：急救把在线会话的虚拟屏抽走 → 会话退 GDI+软编 → 断链。
    ///   c) <paramref name="force"/> 覆盖 b，供现场人工强制。
    ///
    /// 分支日志必须一眼能分辨：每条都以 `[自愈] 分支=a` / `[自愈] 跳过：…` 开头，不做"都写已恢复"。
    /// </summary>
    /// <param name="branch">a=无物理屏无条件恢复；b=物理屏正常+活跃会话→跳过；c=--force 强制；d=物理屏正常无会话→只清残留</param>
    public static bool RestoreTiered(bool force, out string detail, out string branch)
    {
        branch = "d";
        detail = string.Empty;

        List<MonitorInfo> before;
        try
        {
            before = Monitors.Enumerate();
        }
        catch (Exception ex)
        {
            before = new List<MonitorInfo>();
            Log.Warn($"[自愈] 枚举显示器失败（按无物理屏处理）：{ex.Message}");
        }

        MonitorInfo? physical = PickPhysical(before);
        bool virtualAttached = AnyVirtual(before, out string virtualDesc);
        int active = DisplaySessionState.ReadActiveFromDisk(out string activeDetail);

        branch = DecideBranch(physical is not null, virtualAttached, active, force);

        // ── a) 无物理屏：无条件恢复 ──
        if (branch == "a")
        {
            Log.Warn($"[自愈] 分支=a（无物理屏活跃）→ 无条件恢复：当前桌面 {Describe(before)}；虚拟屏={virtualDesc}；"
                     + $"活跃会话：{activeDetail}；--force={force}。判据不看会话——黑屏时能看见屏优先。");
            bool aok = ForceRestorePhysical(out detail);
            if (aok) RequestCaptureRebuild("急救入口 a 分支恢复了物理屏");
            return aok;
        }

        // ── b) 物理屏正常 + 活跃会话 + 虚拟屏挂着：不动 ──
        if (branch == "b")
        {
            MonitorInfo phys = physical!;   // branch!="a" 时物理屏一定在
            detail = $"[自愈] 跳过：物理屏正常（{phys.Name} {(phys.Primary ? "主屏" : "非主屏")}"
                     + $" {phys.Width}×{phys.Height}@{phys.Hz}），存在活跃会话（{activeDetail}），保持现状"
                     + $"｜虚拟屏={virtualDesc}｜现场要强制恢复请加 --force";
            Log.Info(detail);
            return true;
        }

        // ── c) 人工强制 / d) 物理屏正常且没人用：只清残留虚拟屏 + 还主屏 ──
        if (branch == "c")
        {
            Log.Warn($"[自愈] 分支=c（--force 覆盖 b）→ 强制恢复：物理屏正常（{physical!.Name}），"
                     + $"但存在活跃会话（{activeDetail}）且虚拟屏挂着（{virtualDesc}），按人工命令照摘");
        }
        else
        {
            Log.Info($"[自愈] 分支=d（物理屏正常、无活跃会话）→ 只做残留清理：当前桌面 {Describe(before)}；"
                     + $"虚拟屏={virtualDesc}；活跃会话：{activeDetail}");
        }

        bool ok = ForceRestorePhysical(out detail);
        if (ok) RequestCaptureRebuild($"急救入口 {branch} 分支动过拓扑");
        return ok;
    }

    /// <summary>
    /// 急救入口：LanRemote.Agent.exe --restore-display [--force]
    /// 不连控制端、不读配置、不装服务，按 a/b/c 分级做"物理屏挂回 + 虚拟屏摘下 + 物理屏设主屏"。
    /// 返回进程退出码：0 = 物理屏已在活动拓扑且是主屏（或按 b 分支有意跳过）；1 = 没能恢复。
    /// </summary>
    public static int RunRestoreCli(bool force = false)
    {
        Log.Init(Path.Combine(AppContext.BaseDirectory, "restore-display.log"), "LanRemote.RestoreDisplay");
        Log.Info($"显示急救：物理屏挂回 + 虚拟屏摘下 + 物理屏设主屏（不连控制端、不读配置；--force={force}）");

        Console.WriteLine("LanRemote 显示急救");
        Console.WriteLine("  作用：把物理屏挂回桌面并设为主屏，把残留的虚拟屏/超级屏摘掉。");
        Console.WriteLine("  分级：无物理屏→无条件恢复；物理屏正常且有活跃会话→保持现状（--force 可覆盖）");
        Console.WriteLine("  " + StatePath);

        bool ok;
        string branch = string.Empty;
        try
        {
            ok = RestoreTiered(force, out string detail, out branch);
            Console.WriteLine("  " + detail);
        }
        catch (Exception ex)
        {
            Log.Error("显示急救异常：" + ex);
            Console.WriteLine("  显示急救异常：" + ex.Message);
            return 1;
        }

        if (!ok)
        {
            Log.Warn("急救入口没能恢复物理屏，标记保留（下次启动会再试一次）");
        }
        else if (branch == "b")
        {
            Log.Info("[自愈] 分支=b 已跳过，残留标记保留给会话正常收尾处理（不在这里清）");
        }
        else
        {
            ClearMarker($"急救入口已恢复物理屏（分支={branch}）");
        }

        Console.WriteLine("  当前显示输出：");
        try
        {
            foreach (var m in Monitors.Enumerate())
            {
                Console.WriteLine($"    {m}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("    枚举失败：" + ex.Message);
        }

        return ok ? 0 : 1;
    }
}