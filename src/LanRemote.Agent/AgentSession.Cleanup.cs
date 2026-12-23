using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Input;
using LanRemote.Agent.Net;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Roles;
using LanRemote.Shared.Video;

namespace LanRemote.Agent;

public sealed partial class AgentSession
{
    // ─────────────────────────── 退出兜底 ───────────────────────────

    private static bool _exitCleanupHooked;
    private static bool _exitCleanupDone;

    /// <summary>
    /// 挂一次进程退出兜底：服务被 Stop、控制台 Ctrl+C、进程被杀以外能走到 ProcessExit 的场景，
    /// 都要把"虚拟屏 + 关闭屏幕 + 缩放"还原，不能指望 Teardown 一定跑到。
    /// </summary>
    private static void HookProcessExitCleanup()
    {
        if (_exitCleanupHooked) return;
        _exitCleanupHooked = true;
        try
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RunExitCleanup("进程退出");
        }
        catch (Exception ex)
        {
            Log.Warn("挂退出兜底失败：" + ex.Message);
        }
    }

    internal static void RunExitCleanup(string reason)
    {
        if (_exitCleanupDone) return;
        _exitCleanupDone = true;

        // 进程快消失了，这里只做"把机器还原成能用的状态"，任何异常都不能往外抛
        try
        {
            if (VirtualScreen.Active)
            {
                VirtualScreen.TryExit(out string exitDetail);
                Log.Info($"{reason}兜底：退出虚拟屏 {exitDetail}");
            }

            VirtualScreen.DetachVirtualIfAttached(out string dvDetail);
            if (!string.IsNullOrEmpty(dvDetail)) Log.Info($"{reason}兜底：{dvDetail}");

            if (PowerControl.MonitorOn(out string onDetail)) Log.Info($"{reason}兜底：{onDetail}");
            PowerControl.SetScreenOff(false);

            // 缩放（DPI）不在收尾动作里：本版本从头到尾不写被控端缩放，退出时自然也无需还原。
            Log.Info($"{reason}兜底：DPI 只读，不做任何缩放写入");
        }
        catch
        {
            // 忽略：退出路径上不再抛异常
        }
    }
}
