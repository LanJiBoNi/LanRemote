using LanRemote.Shared.Roles;

namespace LanRemote.UnitTests;

/// <summary>
/// 连接码失败限流（AuthRateLimiter）的契约单测：
/// 未到阈值不锁、达到阈值按指数退避锁定且封顶、锁定到期放行、鉴权成功清零、不同来源互不影响。
/// </summary>
public static class AuthRateLimiterTests
{
    public static int Run()
    {
        int failed = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            if (ok)
            {
                Console.WriteLine($"  PASS  {name}");
                return;
            }

            failed++;
            Console.WriteLine($"  FAIL  {name}{(detail == null ? "" : $"  → {detail}")}");
        }

        const long t0 = 1_000_000;

        // 1) 初始允许；前 FreeAttempts-1 次失败不锁定
        var limiter = new AuthRateLimiter();
        Check("初始允许连接", limiter.TryAcquire("a", t0, out int wait0) && wait0 == 0);
        for (int i = 1; i < AuthRateLimiter.FreeAttempts; i++)
        {
            int lockMs = limiter.RecordFailure("a", t0 + i);
            Check($"第 {i} 次失败不锁定", lockMs == 0 && limiter.TryAcquire("a", t0 + i, out _));
        }

        // 2) 第 FreeAttempts 次失败触发锁定，锁定期内拒绝并返回剩余时间
        int firstLock = limiter.RecordFailure("a", t0 + 100);
        Check($"第 {AuthRateLimiter.FreeAttempts} 次失败锁定 {AuthRateLimiter.BaseLockMs}ms",
            firstLock == AuthRateLimiter.BaseLockMs, firstLock.ToString());
        Check("锁定期内拒绝", !limiter.TryAcquire("a", t0 + 101, out int wait1));
        Check("拒绝时剩余时间合理", wait1 == AuthRateLimiter.BaseLockMs - 1, wait1.ToString());
        long unlockAt = t0 + 100 + AuthRateLimiter.BaseLockMs;
        Check("锁定期间再次拒绝", !limiter.TryAcquire("a", unlockAt - 1, out _));

        // 3) 到期放行
        Check("锁定期满后放行", limiter.TryAcquire("a", unlockAt, out int wait2) && wait2 == 0);

        // 4) 再次失败锁定时长翻倍，并以 MaxLockMs 封顶
        int secondLock = limiter.RecordFailure("a", unlockAt);
        Check("再次失败锁定时长翻倍", secondLock == AuthRateLimiter.BaseLockMs * 2, secondLock.ToString());

        int cappedLock = 0;
        long now = unlockAt + secondLock;
        for (int i = 0; i < 12; i++)
        {
            now += AuthRateLimiter.MaxLockMs;
            cappedLock = limiter.RecordFailure("a", now);
        }
        Check("锁定时长封顶 MaxLockMs", cappedLock == AuthRateLimiter.MaxLockMs, cappedLock.ToString());

        // 5) 成功清零
        limiter.RecordSuccess("a");
        Check("成功后失败计数清零", limiter.FailureCount("a") == 0);
        Check("成功后立即可连接", limiter.TryAcquire("a", now + 1, out _));

        // 6) 不同来源互不影响
        var limiter2 = new AuthRateLimiter();
        for (int i = 0; i < AuthRateLimiter.FreeAttempts; i++) limiter2.RecordFailure("bad-ip", t0);
        Check("坏来源被锁", !limiter2.TryAcquire("bad-ip", t0 + 1, out _));
        Check("其它来源不受影响", limiter2.TryAcquire("good-ip", t0 + 1, out _));

        // 7) 过期条目会被清理，避免被来源地址刷爆内存
        var limiter3 = new AuthRateLimiter();
        long baseTime = 10_000_000;
        for (int i = 0; i < 1100; i++)
        {
            limiter3.RecordFailure($"ip-{i}", baseTime);
        }
        long later = baseTime + (long)AuthRateLimiter.MaxLockMs * 10;
        limiter3.RecordFailure("new-ip", later);
        Check("大量过期条目会被清理", limiter3.TrackedCount < 1100, limiter3.TrackedCount.ToString());

        return failed;
    }
}