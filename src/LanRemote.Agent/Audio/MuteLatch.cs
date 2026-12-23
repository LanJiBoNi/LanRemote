using LanRemote.Agent.SystemTools;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 静音锁：控制端按下"静音被控端"之后，被控端本机的静音状态由这个锁独占。
///
/// 现实里静音经常被别人拆掉——音量键、音量面板、某些播放器启动时调 SetMute(false)、
/// 用户拖动系统音量条都可能顺带取消静音。
///
/// 2026-12-13 起用 25ms 轮询，但音量键/音量面板取消静音的瞬间，Windows 会先放开声音
/// 再等下一拍轮询，音量开大时仍有极短的"漏音"。现在改为：
///   1) WASAPI IAudioEndpointVolumeCallback 事件回调：端点静音位/音量一变，CoreAudio
///      立刻回调，在回调里直接把静音按回去并把主音量压到 0（同一瞬间消音）；
///   2) 上锁期间把主音量也置 0（记住原值，解锁/断开时恢复）：即使事件回调有一两毫秒延迟，
///      音量键从 0 往上加时漏出的幅度也极小，听不出来；
///   3) 仍然保留 8ms 轮询作为兜底（回调注册失败/端点切换），并用默认端点 id 检测设备切换。
/// 只有控制端再发 MuteOff、或者会话断开，锁才会松开并恢复原来的音量。
/// </summary>
public static class MuteLatch
{
    /// <summary>上锁期间的兜底轮询间隔：事件回调为主，8ms 只防极端情况下回调丢失。</summary>
    private const int ArmedPollMs = 8;

    /// <summary>没上锁时不用盯，睡长一点省 CPU。</summary>
    private const int IdlePollMs = 250;

    private static readonly object Sync = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static Thread? _thread;
    private static volatile bool _wanted;
    private static volatile bool _running;
    private static volatile bool _everArmed;
    private static int _reapplied;

    private static AudioControl.EndpointVolumeSession? _session;
    private static bool _savedVolumeValid;
    private static float _savedVolume = 1f;
    private static int _enforceGuard;
    private static long _lastBindCheckTicks;
    private static long _lastErrorLogTicks;
    private static bool _keyGuardLogged;

    /// <summary>控制端要求静音：上锁。第一次调用会立刻按回去一次，不依赖外面先 SetMute。</summary>
    public static void Arm()
    {
        lock (Sync)
        {
            bool already = _wanted;
            _wanted = true;
            _everArmed = true;
            if (!already) _reapplied = 0;

            if (!_running)
            {
                _running = true;
                _thread = new Thread(Loop) { IsBackground = true, Name = "audio-mute-latch" };
                _thread.Start();
            }
        }

        Wake.Set();

        // 上锁期间吞掉键盘音量键：Windows 按音量+会先取消静音，挡在源头就没有那一下漏音
        if (VolumeKeyGuard.Start(out string guardError))
        {
            if (!_keyGuardLogged)
            {
                _keyGuardLogged = true;
                Log.Info("音频：静音锁已接管键盘音量键（静音期间不响应音量+/−/静音键）");
            }
        }
        else
        {
            long now = Environment.TickCount64;
            if (now - _lastErrorLogTicks >= 3000)
            {
                Log.Warn($"音频：音量键拦截不可用（{guardError}），仅靠事件回调与短轮询兜底");
            }
        }
    }

    /// <summary>
    /// 控制端取消静音：解锁。<paramref name="restore"/> 为真时顺手把系统恢复成不静音（断开收尾用）；
    /// 无论 restore 与否，都会把上锁期间压到 0 的主音量还原回用户原来的值。
    /// </summary>
    public static void Disarm(bool restore)
    {
        lock (Sync)
        {
            _wanted = false;
            _running = false;
        }

        Wake.Set();
        VolumeKeyGuard.Stop();
        _keyGuardLogged = false;
        var thread = _thread;
        if (thread != null && thread != Thread.CurrentThread)
        {
            try { thread.Join(800); } catch { /* 忽略 */ }
        }

        AudioControl.EndpointVolumeSession? session;
        bool savedValid;
        float saved;
        lock (Sync)
        {
            session = _session;
            _session = null;
            savedValid = _savedVolumeValid;
            saved = _savedVolume;
            _savedVolumeValid = false;
            _thread = null;
        }

        if (session != null)
        {
            try
            {
                // 先还原主音量，再按需要解除静音：避免在旧的大音量下先开声再调音量。
                if (savedValid) session.SetVolumeScalar(saved);
                if (restore && session.GetState(out bool stillMuted, out _) && stillMuted)
                {
                    session.SetMute(false);
                }
            }
            catch
            {
                // 退出路径异常忽略
            }
            finally
            {
                session.Dispose();
            }

            if (restore)
            {
                string volumeText = savedValid ? $"主音量 {saved * 100:F0}%" : "原状态";
                Log.Info($"音频：静音锁已解除，已恢复被控端本机音量（{volumeText}）");
            }
        }
        else if (restore && _everArmed)
        {
            // 端点会话没建起来（无默认播放设备等）：退回旧逻辑，别把系统留在静音
            try
            {
                if (AudioControl.TryGetMute(out bool muted) && muted)
                {
                    AudioControl.SetMute(false, out _);
                    Log.Info("音频：会话结束，已把被控端本机恢复为不静音");
                }
            }
            catch { /* 忽略 */ }
        }

        if (restore) _everArmed = false;
    }

    public static bool Active => _wanted;

    private static void Loop()
    {
        while (_running)
        {
            try
            {
                if (_wanted)
                {
                    EnsureBound();

                    // 设备切换检查（每 1s）：默认播放端点换了就把静音锁迁过去
                    long now = Environment.TickCount64;
                    if (now - _lastBindCheckTicks >= 1000)
                    {
                        _lastBindCheckTicks = now;
                        CheckDefaultEndpointChanged();
                    }

                    EnforceBound("poll");
                }
            }
            catch
            {
                // 读不到端点（设备切换中）就跳过这一轮，下一轮再试
            }

            Wake.WaitOne(_wanted ? ArmedPollMs : IdlePollMs);
        }
    }

    private static void EnsureBound()
    {
        var current = Volatile.Read(ref _session);
        if (current is { IsOpen: true }) return;

        lock (Sync)
        {
            if (!_wanted || !_running) return;
            if (_session is { IsOpen: true }) return;

            var session = new AudioControl.EndpointVolumeSession();
            string error;
            // 回调只做最轻的判断，真正 COM 调用在 EnforceSession 里并做并发保护
            bool ok = session.Open(OnEndpointChanged, out error);
            if (!ok)
            {
                session.Dispose();
                long now = Environment.TickCount64;
                if (now - _lastErrorLogTicks >= 3000)
                {
                    _lastErrorLogTicks = now;
                    Log.Warn($"音频：静音锁绑定默认端点失败（{error}），继续轮询兜底");
                }
                return;
            }

            // 上锁前先记住用户原来的主音量，解锁/断开时还原
            if (!_savedVolumeValid && session.GetState(out _, out float vol))
            {
                _savedVolume = vol;
                _savedVolumeValid = true;
            }

            _session = session;
            Log.Info($"音频：静音锁已绑定端点（事件回调 + 8ms 兜底轮询），主音量原值 {_savedVolume * 100:F0}%");
        }
    }

    private static void CheckDefaultEndpointChanged()
    {
        var current = Volatile.Read(ref _session);
        if (current == null) return;
        if (!AudioControl.TryGetDefaultEndpointId(out string id) || string.IsNullOrEmpty(id)) return;
        if (string.Equals(current.EndpointId, id, StringComparison.OrdinalIgnoreCase)) return;

        Log.Info("音频：默认播放端点已变化，把静音锁迁移到新端点");
        bool savedValid;
        float saved;
        lock (Sync)
        {
            if (!_wanted || !_running) return;
            if (!ReferenceEquals(_session, current)) return;
            _session = null;
            savedValid = _savedVolumeValid;
            saved = _savedVolume;
            _savedVolumeValid = false;
        }

        try
        {
            // 旧端点：恢复端点原音量并解除静音，避免设备切走后旧端点永久停在静音/零音量
            if (savedValid) current.SetVolumeScalar(saved);
            if (current.GetState(out bool muted, out _) && muted) current.SetMute(false);
        }
        catch { /* 忽略 */ }
        finally
        {
            current.Dispose();
        }
    }

    private static void OnEndpointChanged(bool muted, float volume)
    {
        if (!_wanted) return;
        // 已经被我们压成"静音 + 音量 0"时不再重复操作，避免自己触发自己的回调循环
        if (muted && volume <= 0.0001f) return;

        var session = Volatile.Read(ref _session);
        if (session == null) return;
        // 直接用通知里带的状态：少两次 COM 往返，把消音时间压到最短
        EnforceSession(session, "事件", knownMuted: muted, knownVolume: volume);
        Wake.Set();
    }

    private static void EnforceBound(string source)
    {
        var session = Volatile.Read(ref _session);
        if (session == null) return;
        EnforceSession(session, source);
    }

    private static bool EnforceSession(AudioControl.EndpointVolumeSession session, string source,
        bool? knownMuted = null, float? knownVolume = null)
    {
        if (Interlocked.Exchange(ref _enforceGuard, 1) == 1) return false;
        try
        {
            bool muted;
            float volume;
            if (knownMuted.HasValue && knownVolume.HasValue)
            {
                muted = knownMuted.Value;
                volume = knownVolume.Value;
            }
            else if (!session.GetState(out muted, out volume))
            {
                return false;
            }

            if (muted && volume <= 0.0001f) return false;

            bool changed = false;
            // 先把主音量压 0（混音器立刻按 0 衰减），再补静音位：即使静音位 RPC 慢一丁点，
            // 漏出来的也只有 0 幅度。顺序反过来时，高音量下会先以原音量放响一帧。
            if (volume > 0.0001f)
            {
                session.SetVolumeScalar(0f);
                changed = true;
            }

            if (!muted)
            {
                session.SetMute(true);
                changed = true;
            }

            if (changed)
            {
                int n = Interlocked.Increment(ref _reapplied);
                if (n == 1 || n % 10 == 0)
                {
                    Log.Info($"音频：检测到被控端本机静音被外部取消（来源={source}），已立即按回（第 {n} 次）——" +
                             "静音与主音量只由控制端开关决定");
                }
            }

            return changed;
        }
        catch
        {
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _enforceGuard, 0);
        }
    }
}