using LanRemote.Agent.SystemTools;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 静音锁：控制端按下"静音被控端"之后，被控端本机的静音状态由这个锁独占。
///
/// 现实里静音经常被别人拆掉——音量键、音量面板、某些播放器启动时调 SetMute(false)、
/// 用户拖动系统音量条都可能顺带取消静音。以前只是"按下那一刻静一次"，
/// 所以用户一边说"我静音了"，一边又被别的东西放开了，体验就是"怎么又出声了"。
///
/// 这里改成持续盯：每 25ms 读一次默认播放端点的静音位，一旦发现被放开就立刻按回去，
/// 只记一行日志（不刷屏）。只有控制端再发 MuteOff、或者会话断开，锁才会松开。
///
/// 2026-12-13 用户反馈"音量开大时还是会漏一点声音"：根因就是原来 400ms 的轮询窗 ——
/// 音量键在 Windows 上会顺带取消静音，接着最长 400ms 的声音会照原音量放出来，
/// 音量开到最大时那一下很响。轮询降到 25ms 之后泄漏窗只剩一帧左右（听不出来）。
/// </summary>
public static class MuteLatch
{
    /// <summary>上锁期间的轮询间隔：25ms ≈ 一帧音频，泄漏听不出来。</summary>
    private const int ArmedPollMs = 25;

    /// <summary>没上锁时不用盯，睡长一点省 CPU。</summary>
    private const int IdlePollMs = 250;

    private static readonly object Sync = new();
    private static Thread? _thread;
    private static volatile bool _wanted;
    private static volatile bool _running;
    private static volatile bool _everArmed;
    private static int _reapplied;

    /// <summary>控制端要求静音：上锁。第一次调用会立刻按回去一次，不依赖外面先 SetMute。</summary>
    public static void Arm()
    {
        lock (Sync)
        {
            _wanted = true;
            _everArmed = true;
            _reapplied = 0;

            if (!_running)
            {
                _running = true;
                _thread = new Thread(Loop) { IsBackground = true, Name = "audio-mute-latch" };
                _thread.Start();
            }
        }
    }

    /// <summary>控制端取消静音：解锁。<paramref name="restore"/> 为真时顺手把系统恢复成不静音（断开收尾用）。</summary>
    public static void Disarm(bool restore)
    {
        lock (Sync)
        {
            _wanted = false;
            _running = false;
        }

        if (!restore) return;

        // 只有确实是我们锁过、并且现在还是静音，才恢复；别把用户自己按的静音也一并解开
        if (_everArmed && AudioControl.TryGetMute(out bool muted) && muted)
        {
            AudioControl.SetMute(false, out _);
            Log.Info("音频：会话结束，已把被控端本机恢复为不静音");
        }

        _everArmed = false;
    }

    public static bool Active => _wanted;

    private static void Loop()
    {
        while (_running)
        {
            try
            {
                if (_wanted && AudioControl.TryGetMute(out bool muted) && !muted)
                {
                    AudioControl.SetMute(true, out _);
                    _reapplied++;

                    // 头一次要明确说出来（用户排障时最需要这一行），之后每 10 次汇总一次，免得刷屏
                    if (_reapplied == 1 || _reapplied % 10 == 0)
                    {
                        Log.Info($"音频：检测到被控端本机静音被外部取消，已按回（第 {_reapplied} 次）——" +
                                 "静音状态只由控制端开关决定");
                    }
                }
            }
            catch
            {
                // 读不到端点（设备切换中）就跳过这一轮，下一轮再试
            }

            Thread.Sleep(_wanted ? ArmedPollMs : IdlePollMs);
        }
    }
}