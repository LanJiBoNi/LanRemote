using LanRemote.Shared;
using LanRemote.Shared.Video;
using System.Text.Json;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 会话级显示状态的持久化 + 控制端租约（对齐 CrossDesk 的官方口径：
/// 「自动记住各显示器偏好，在最后一个控制端断开后恢复原显示模式」）。
///
/// 两个职责分得很清楚：
///   1) 租约：任何一个控制端连着就不能把被控端从虚拟屏拉回物理屏。新控制端接管旧会话时，
///      旧会话 Teardown 里的"退出虚拟屏/摘虚拟屏/还原分辨率"必须被拦住——否则接管瞬间
///      物理屏亮一下又灭，用户看到的是"每次重连都黑屏一次"。
///   2) 偏好：用户在客户端选的档（W×H / 跟随方式）落到磁盘，会话重连/进程重启后照着恢复，
///      不用等用户再点一次下拉。
/// </summary>
public static class DisplaySessionState
{
    private static readonly object Gate = new();
    private static int _controllers;

    /// <summary>无锁旁路：心跳节流路径上判断"还有没有控制端"，避免每次都抢 Gate。</summary>
    private static int _controllersHint;

    /// <summary>控制端连上时调用，返回当前连着的控制端个数。</summary>
    public static int Acquire()
    {
        lock (Gate)
        {
            _controllers++;
            Interlocked.Exchange(ref _controllersHint, _controllers);
            PersistControllers();
            Log.Info($"[租约] 控制端接入，当前控制端数={_controllers}");
            return _controllers;
        }
    }

    /// <summary>控制端断开时调用，返回剩余控制端个数（0 = 这是最后一个）。</summary>
    public static int Release()
    {
        lock (Gate)
        {
            if (_controllers > 0) _controllers--;
            Interlocked.Exchange(ref _controllersHint, _controllers);
            PersistControllers();
            Log.Info($"[租约] 控制端断开，剩余控制端数={_controllers}{(_controllers == 0 ? "（允许还原显示模式）" : "（保持虚拟屏）")}");
            return _controllers;
        }
    }

    private static long _lastPersistTicks;

    /// <summary>
    /// 活跃会话心跳（会话每秒的统计循环里调）。急救入口靠这份文件的"新鲜度"判断有没有人在用虚拟屏；
    /// 不刷心跳，跑超过 2 分钟的会话就会被当成"过期记录"，急救于是一刀把它的虚拟屏抽走。
    /// 节流到 15s 一次，落盘开销可忽略。
    /// </summary>
    public static void Heartbeat()
    {
        if (Volatile.Read(ref _controllersHint) <= 0) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastPersistTicks) < 15000) return;
        lock (Gate)
        {
            if (_controllers <= 0) return;
            Interlocked.Exchange(ref _lastPersistTicks, now);
            PersistControllers();
        }
    }

    /// <summary>把"当前有几个控制端连着"落到磁盘（state/active-sessions.json）。
    ///
    /// 为什么要落盘：急救入口 <c>--restore-display</c> 是**另一个进程**，它内存里的计数恒为 0，
    /// 光看自己的 Count 会把"正在用虚拟屏的在线会话"当成"没人用"，一跑急救就把会话的虚拟屏抽走——
    /// 2026-12-18 采屏整条垮掉就是这条路。落盘之后急救进程能读到真实在坐人数。
    /// </summary>
    private static void PersistControllers()
    {
        try
        {
            string path = ActiveStatePath;
            if (_controllers <= 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var st = new ActiveState { Controllers = _controllers, At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
            File.WriteAllText(path, JsonSerializer.Serialize(st, JsonOpts));
            Interlocked.Exchange(ref _lastPersistTicks, Environment.TickCount64);
        }
        catch (Exception ex)
        {
            Log.Warn($"[租约] 活跃会话落盘失败（急救入口会读不到在坐人数）：{ex.Message}");
        }
    }

    /// <summary>跨进程读"现在有几个控制端连着"（急救入口用）。读不到/文件过期一律当 0。</summary>
    public static int ReadActiveFromDisk(out string detail)
    {
        detail = "无活跃会话记录";
        try
        {
            string path = ActiveStatePath;
            if (!File.Exists(path)) return 0;
            var st = JsonSerializer.Deserialize<ActiveState>(File.ReadAllText(path), JsonOpts);
            if (st is null || st.Controllers <= 0) return 0;

            // 心跳过期就不算活跃：①早于本次开机（断电/重启前那份记录，进程早没了）；
            // ②或 120s 内没刷新（进程被强杀留下的旧文件）。否则急救会被"幽灵会话"一直挡在 b 分支。
            DateTime now = DateTime.Now;
            DateTime bootAt = now.AddMilliseconds(-Environment.TickCount64);
            DateTime at;
            if (DateTime.TryParse(st.At, out at))
            {
                if (at < bootAt.AddSeconds(-5))
                {
                    detail = $"记录早于本次开机（{st.Controllers} 个，{st.At}，开机 {bootAt:HH:mm:ss}）→ 视为过期";
                    return 0;
                }

                if ((now - at).TotalSeconds > 120)
                {
                    detail = $"记录已过期（{st.Controllers} 个，最后刷新 {st.At}）";
                    return 0;
                }
            }

            detail = $"磁盘记录 {st.Controllers} 个控制端（最后刷新 {st.At}）";
            return st.Controllers;
        }
        catch (Exception ex)
        {
            detail = $"读取失败：{ex.Message}";
            return 0;
        }
    }

    private sealed class ActiveState
    {
        public int Controllers { get; set; }
        public string At { get; set; } = string.Empty;
    }

    private static string ActiveStatePath
    {
        get
        {
            try
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "state");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "active-sessions.json");
            }
            catch
            {
                return Path.Combine(AppContext.BaseDirectory, "active-sessions.json");
            }
        }
    }

    public static int Count
    {
        get { lock (Gate) return _controllers; }
    }

    /// <summary>true = 当前这个会话就是最后一个（断开时要还原），false = 还有别的控制端/接管在即，保住虚拟屏。</summary>
    public static bool IsLastController => Count <= 1;

    /// <summary>磁盘上的显示偏好（用户选的那一档 + 原生快照）。</summary>
    public sealed class Preference
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public int Follow { get; set; }
        public int NativeWidth { get; set; }
        public int NativeHeight { get; set; }
        public int NativeHz { get; set; }
        public string DeviceName { get; set; } = string.Empty;
        public string SavedAt { get; set; } = string.Empty;

        public bool IsValid => Width > 0 && Height > 0;
    }

    private static string StatePath
    {
        get
        {
            try
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "state");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "display-preference.json");
            }
            catch
            {
                return Path.Combine(AppContext.BaseDirectory, "display-preference.json");
            }
        }
    }

    public static void SavePreference(int width, int height, int follow, NativeSnapshot? native)
    {
        try
        {
            var p = new Preference
            {
                Width = width,
                Height = height,
                Follow = follow,
                NativeWidth = native?.NativeW ?? 0,
                NativeHeight = native?.NativeH ?? 0,
                NativeHz = native?.NativeRefreshHz ?? 0,
                DeviceName = native?.DeviceName ?? string.Empty,
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            File.WriteAllText(StatePath, JsonSerializer.Serialize(p, JsonOpts));
            Log.Info($"[偏好] 已记录显示偏好 {width}×{height}（follow={follow}，原生 {(native is null ? "unknown" : $"{native.NativeW}×{native.NativeH}")}）");
        }
        catch (Exception ex)
        {
            Log.Warn($"[偏好] 写入失败：{ex.Message}");
        }
    }

    public static Preference? LoadPreference()
    {
        try
        {
            if (!File.Exists(StatePath)) return null;
            var p = JsonSerializer.Deserialize<Preference>(File.ReadAllText(StatePath), JsonOpts);
            return p is { IsValid: true } ? p : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"[偏好] 读取失败：{ex.Message}");
            return null;
        }
    }

    public static void ClearPreference()
    {
        try
        {
            if (File.Exists(StatePath)) File.Delete(StatePath);
            Log.Info("[偏好] 已清除显示偏好（回到跟随被控端/原生）");
        }
        catch (Exception ex)
        {
            Log.Warn($"[偏好] 清除失败：{ex.Message}");
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
}
