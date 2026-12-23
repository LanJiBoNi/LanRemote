namespace LanRemote.Shared.Roles;

/// <summary>
/// 连接码失败限流（纯策略、线程安全、不碰时钟）：
/// 同一来源 IP 连续鉴权失败达到阈值后按指数退避短暂锁定，鉴权成功即清零。
///
/// 目的：未鉴权连接既不能在握手前顶掉在线会话，也不能无限次猜连接码。
/// 锁定只针对"失败来源"，正常在线会话不受影响。
/// </summary>
public sealed class AuthRateLimiter
{
    /// <summary>连续失败多少次后开始锁定。</summary>
    public const int FreeAttempts = 5;

    /// <summary>首次锁定时长（毫秒）。</summary>
    public const int BaseLockMs = 30_000;

    /// <summary>单次锁定时长上限（毫秒）。</summary>
    public const int MaxLockMs = 300_000;

    /// <summary>条目数超过该值时清理过期记录，避免被来源地址刷爆内存。</summary>
    private const int PruneThreshold = 1024;

    private sealed class Entry
    {
        public int Failures;
        public long LockedUntilMs;
        public long LastSeenMs;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>该来源当前是否允许尝试握手；被锁定时返回剩余毫秒数。</summary>
    public bool TryAcquire(string key, long nowMs, out int retryAfterMs)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out Entry? e) || e.LockedUntilMs <= nowMs)
            {
                retryAfterMs = 0;
                return true;
            }

            retryAfterMs = (int)Math.Min(int.MaxValue, e.LockedUntilMs - nowMs);
            return false;
        }
    }

    /// <summary>记录一次鉴权失败，返回本次新施加的锁定时长（0 = 还没到锁定阈值）。</summary>
    public int RecordFailure(string key, long nowMs)
    {
        lock (_gate)
        {
            if (_entries.Count >= PruneThreshold) Prune(nowMs);

            if (!_entries.TryGetValue(key, out Entry? e))
            {
                e = new Entry();
                _entries[key] = e;
            }

            e.LastSeenMs = nowMs;
            if (e.Failures < int.MaxValue) e.Failures++;

            if (e.Failures < FreeAttempts)
            {
                e.LockedUntilMs = 0;
                return 0;
            }

            // 第 5 次失败锁 30s，之后每次再失败翻倍，封顶 5 分钟。
            int exp = Math.Min(10, e.Failures - FreeAttempts);
            long lockMs = Math.Min(MaxLockMs, (long)BaseLockMs << exp);
            e.LockedUntilMs = nowMs + lockMs;
            return (int)lockMs;
        }
    }

    /// <summary>鉴权成功：清掉该来源的失败记录。</summary>
    public void RecordSuccess(string key)
    {
        lock (_gate)
        {
            _entries.Remove(key);
        }
    }

    /// <summary>当前连续失败次数（诊断 / 测试用）。</summary>
    public int FailureCount(string key)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key, out Entry? e) ? e.Failures : 0;
        }
    }

    /// <summary>当前被跟踪的来源数（诊断 / 测试用）。</summary>
    public int TrackedCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    private void Prune(long nowMs)
    {
        // 先清掉"锁已过期且很久没再出现"的条目；极端情况下仍满，就丢掉最久没动静的一半。
        long cutoff = nowMs - (long)MaxLockMs * 2;
        var stale = new List<string>();
        foreach (KeyValuePair<string, Entry> kv in _entries)
        {
            if (kv.Value.LockedUntilMs <= nowMs && kv.Value.LastSeenMs < cutoff) stale.Add(kv.Key);
        }

        foreach (string k in stale) _entries.Remove(k);

        if (_entries.Count >= PruneThreshold)
        {
            var oldest = _entries.OrderBy(kv => kv.Value.LastSeenMs)
                .Take(_entries.Count / 2)
                .Select(kv => kv.Key)
                .ToList();
            foreach (string k in oldest) _entries.Remove(k);
        }
    }
}