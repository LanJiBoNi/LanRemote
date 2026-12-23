using LanRemote.Agent.Capture;
using LanRemote.Agent.SystemTools;

namespace LanRemote.Agent;

public sealed partial class AgentSession
{
    /// <summary>
    /// 进入虚拟屏后把会话状态一次对齐到虚拟屏实测值：编码锁定宽高、刷新率口径、显示器索引与注入器。
    /// 显式调用方：关闭屏幕（MonitorOff）与自动切屏。避免沿用物理屏的 _modeRefreshHz 把虚拟屏高刷错杀/错放。
    /// </summary>
    private void ApplyVirtualDisplayState(int fallbackHz, string? deviceName)
    {
        int vw = VirtualScreen.LastModeWidth > 0 ? VirtualScreen.LastModeWidth : VirtualScreen.CurrentMode().Width;
        int vh = VirtualScreen.LastModeHeight > 0 ? VirtualScreen.LastModeHeight : VirtualScreen.CurrentMode().Height;
        if (vw > 0 && vh > 0)
        {
            _encodeLocked = true;
            _encodeLockW = vw;
            _encodeLockH = vh;
        }

        _outputWidth = 0;
        _outputHeight = 0;
        _modeRefreshHz = VirtualScreen.LastModeHz > 0 ? VirtualScreen.LastModeHz : fallbackHz;

        try
        {
            var list = Monitors.Enumerate();
            if (list.Count == 0) return;
            _monitors = list;
            string? target = string.IsNullOrEmpty(deviceName) ? VirtualScreen.VirtualDeviceName : deviceName;
            int idx = !string.IsNullOrEmpty(target)
                ? _monitors.FindIndex(m => string.Equals(m.Name, target, StringComparison.OrdinalIgnoreCase))
                : -1;
            if (idx < 0) idx = _monitors.FindIndex(m => m.Virtual && m.Primary);
            if (idx < 0) idx = _monitors.FindIndex(m => m.Virtual);
            if (idx < 0) idx = _monitors.FindIndex(m => m.Primary);
            _monitorIndex = idx >= 0 ? idx : 0;
            try { _injector?.SetMonitor(_monitors[_monitorIndex]); } catch { /* 注入器与视频独立，重建异常不影响会话 */ }
        }
        catch
        {
            // 枚举失败交给 CaptureLoop 几何检查兜底
        }
    }

    /// <summary>退出虚拟屏后把会话状态复位到物理屏：编码锁定/刷新率口径回到原生快照，并优先选非虚拟主屏。</summary>
    private void ApplyPhysicalDisplayState()
    {
        ResetEncodeLockToPhysical();
        try
        {
            var list = Monitors.Enumerate();
            if (list.Count == 0) return;
            _monitors = list;
            int idx = _monitors.FindIndex(m => !m.Virtual && m.Primary);
            if (idx < 0) idx = _monitors.FindIndex(m => !m.Virtual);
            if (idx < 0) idx = _monitors.FindIndex(m => m.Primary);
            _monitorIndex = idx >= 0 ? idx : 0;
            try { _injector?.SetMonitor(_monitors[_monitorIndex]); } catch { /* 忽略 */ }
        }
        catch
        {
            // 枚举失败交给 CaptureLoop 几何检查兜底
        }
    }
}