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

    /// <summary>控制端连上时调用，返回当前连着的控制端个数。</summary>
    public static int Acquire()
    {
        lock (Gate)
        {
            _controllers++;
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
            Log.Info($"[租约] 控制端断开，剩余控制端数={_controllers}{(_controllers == 0 ? "（允许还原显示模式）" : "（保持虚拟屏）")}");
            return _controllers;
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
