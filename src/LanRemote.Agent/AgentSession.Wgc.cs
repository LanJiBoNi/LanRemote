using System.Diagnostics;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;

namespace LanRemote.Agent;

public partial class AgentSession
{
    private bool IsWgcActive => _capture is WgcScreenCapture or DxgiDupScreenCapture;

    /// <summary>
    /// 判断这块输出是不是虚拟屏：优先看枚举阶段由驱动身份/适配器识别出的 Virtual 标记，
    /// 不再只靠 \\.\DISPLAYnn 名字——VDD 补档重启后编号会从 DISPLAY54 变成 DISPLAY25，
    /// 只比名字会失效，进而误把虚拟屏交给 ddagrab 抓出错位斜纹画面。
    /// </summary>
    private static bool IsVirtualMonitor(MonitorInfo m)
        => m.Virtual || (!string.IsNullOrEmpty(VirtualScreen.VirtualDeviceName)
                         && string.Equals(m.Name, VirtualScreen.VirtualDeviceName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 虚拟屏抓屏首选 Windows Graphics Capture：系统合成后的 GPU 纹理回读，跟随虚拟屏刷新率，
    /// 可真实输出 120/144fps（gdigrab 被 ffmpeg 硬限制在 60fps，只能靠 fps 滤镜补重复帧）。
    /// 启动失败时返回 false，由调用方回退原有 gdigrab 路径，保证老系统仍可用。
    /// </summary>
    private bool TryStartWgcVirtual(MonitorInfo monitor, int fps, int bitrate)
    {
        if (PlanCodec() is not (VideoCodec.H264 or VideoCodec.H265) || _ffmpegPath == null || _trueColor) return false;
        IScreenCapture? grab = null;
        H264Encoder? enc = null;
        long sw = Environment.TickCount64;
        try
        {
            grab = new WgcScreenCapture(monitor, _outputWidth, _outputHeight);
            if (grab is WgcScreenCapture wgc && !wgc.WaitForFirstFrame(1500))
                throw new InvalidOperationException("WGC 1500ms 内未收到首帧（虚拟屏可能未挂到桌面）");

            enc = new H264Encoder(_ffmpegPath)
            {
                ClockOffsetMs = _clockOffsetMs,
                ClockAligned = _clockAligned,
                ClockSource = () => (_clockOffsetMs, _clockAligned),
                Hevc = PlanCodec() == VideoCodec.H265,
                TrueColor = _trueColor,
                InputNv12 = grab is WgcScreenCapture,
            };
            long before = Interlocked.Read(ref _framesSent);
            enc.StartWithOutput(grab.Width, grab.Height, fps, bitrate, OnPacket, 0, 0);
            // 进程内抓屏由主循环 CaptureLoop 取帧喂给编码器，必须先挂上再等出帧，
            // 否则主循环看不到 _capture/_encoder，永远没人 PushFrame（起流判定必然超时）。
            _capture = grab;
            _encoder = enc;
            long t0 = Environment.TickCount64;
            bool flowing = false;
            while (Environment.TickCount64 - t0 < 1500)
            {
                if (Interlocked.Read(ref _framesSent) - before >= 3) { flowing = true; break; }
                if (!enc.IsAlive) break;
                Thread.Sleep(30);
            }
            if (!flowing)
                throw new InvalidOperationException(enc.LastStartError is { Length: > 0 } err
                    ? err : "WGC 起流后 1500ms 内没有编码帧");

            Log.Info($"抓屏后端：WGC 虚拟屏 {grab.Width}×{grab.Height} @({monitor.X},{monitor.Y}) "
                     + $"{fps}fps（GPU 转 NV12 直送编码器，绕过 ddagrab 错位与 gdigrab 60fps 上限，启动 {Environment.TickCount64 - sw}ms）");
            return true;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_capture, grab)) _capture = null;
            if (ReferenceEquals(_encoder, enc)) _encoder = null;
            try { enc?.Dispose(); } catch { /* 忽略 */ }
            try { grab?.Dispose(); } catch { /* 忽略 */ }
            Log.Info($"[WGC] 不可用：{ex.Message}，改试 DXGI Desktop Duplication");
            enc = null;
            grab = null;
        }

        try
        {
            grab = new DxgiDupScreenCapture(monitor, _outputWidth, _outputHeight);
            if (grab is DxgiDupScreenCapture dup && !dup.WaitForFirstFrame(1800))
                throw new InvalidOperationException("DXGI 复制 1800ms 内未收到首帧");
            enc = new H264Encoder(_ffmpegPath)
            {
                ClockOffsetMs = _clockOffsetMs,
                ClockAligned = _clockAligned,
                ClockSource = () => (_clockOffsetMs, _clockAligned),
                Hevc = PlanCodec() == VideoCodec.H265,
                TrueColor = _trueColor,
                InputNv12 = true,
            };
            long before = Interlocked.Read(ref _framesSent);
            enc.StartWithOutput(grab.Width, grab.Height, fps, bitrate, OnPacket, 0, 0);
            _capture = grab;
            _encoder = enc;
            long t0 = Environment.TickCount64;
            bool flowing = false;
            while (Environment.TickCount64 - t0 < 1800)
            {
                if (Interlocked.Read(ref _framesSent) - before >= 3) { flowing = true; break; }
                if (!enc.IsAlive) break;
                Thread.Sleep(30);
            }
            if (!flowing)
                throw new InvalidOperationException(enc.LastStartError is { Length: > 0 } err
                    ? err : "DXGI 复制起流后 1800ms 内没有编码帧");
            Log.Info($"抓屏后端：DXGI 复制 虚拟屏 {grab.Width}×{grab.Height} @({monitor.X},{monitor.Y}) "
                     + $"{fps}fps（自管 RowPitch + GPU 转 NV12，绕过 WGC 服务缺失与 ddagrab 错位）");
            return true;
        }
        catch (Exception ex2)
        {
            if (ReferenceEquals(_capture, grab)) _capture = null;
            if (ReferenceEquals(_encoder, enc)) _encoder = null;
            try { enc?.Dispose(); } catch { /* 忽略 */ }
            try { grab?.Dispose(); } catch { /* 忽略 */ }
            Log.Warn($"[DXGI复制] 虚拟屏抓屏启动失败，回退 gdigrab：{ex2.Message}");
            return false;
        }
    }

    /// <summary>
    /// 高帧率节拍：按绝对截止时间补齐到 1/fps。Thread.Sleep 只用于剩余时间充足的部分，
    /// 最后 1ms 用自旋对齐，避免 Windows Sleep 粒度把 120fps（8.33ms）拖成 110fps。
    /// </summary>
    private static void PaceFrame(long startTicks, int fps)
    {
        long deadline = startTicks + (long)(Stopwatch.Frequency / (double)Math.Max(5, fps));
        while (true)
        {
            long left = deadline - Stopwatch.GetTimestamp();
            if (left <= 0) break;
            double ms = left * 1000.0 / Stopwatch.Frequency;
            if (ms > 1.5) Thread.Sleep((int)(ms - 1.0));
            else Thread.SpinWait(120);
        }
    }

    /// <summary>
    /// 虚拟屏驱动重启/重枚举后 Windows 偶尔会把模式落回默认 3840×2160@60。
    /// 几何巡检发现虚拟屏尺寸和请求档不符时，先把目标模式重新套回去，而不是按错误尺寸重建管线。
    /// </summary>
    private bool TryRepairVirtualMode(out int virtualIndex)
    {
        virtualIndex = -1;
        if (!VirtualScreen.Active || VirtualScreen.LastModeWidth <= 0) return false;
        var latest = Monitors.Enumerate();
        virtualIndex = latest.FindIndex(IsVirtualMonitor);
        if (virtualIndex < 0) return false;
        var cur = latest[virtualIndex];
        if (cur.Width == VirtualScreen.LastModeWidth && cur.Height == VirtualScreen.LastModeHeight) return false;
        int hz = Math.Max(VirtualScreen.LastModeHz, _maxFps);
        Log.Warn($"[虚拟屏] 检测到模式被重置为 {cur.Width}×{cur.Height}@{cur.Hz}Hz，"
                 + $"重新套回 {VirtualScreen.LastModeWidth}×{VirtualScreen.LastModeHeight}@{hz}Hz");
        bool ok = VirtualScreen.ApplyActiveMode(VirtualScreen.LastModeWidth, VirtualScreen.LastModeHeight, hz, out string detail);
        Log.Info($"[虚拟屏] 重套模式{(ok ? "成功" : "失败")}：{detail}");
        if (!ok) return false;
        var after = Monitors.Enumerate();
        int idx = after.FindIndex(IsVirtualMonitor);
        if (idx < 0) return false;
        virtualIndex = idx;
        _monitors = after;
        return true;
    }
}