// tests/MobileResilience/BackoffChecks.cs（新增）
using ApexShell.Mobile.Security.Resilience;

internal static class BackoffChecks
{
    internal static void Run()
    {
        var policy = new ReconnectPolicy();

        // 指数曲线（零抖动 = random 0.5）
        TimeSpan[] expected = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)];
        for (int attempt = 1; attempt <= expected.Length; attempt++)
        {
            Harness.Equal(expected[attempt - 1], policy.DelayFor(attempt, 0.5),
                $"第 {attempt} 次退避 = {expected[attempt - 1].TotalSeconds}s");
        }

        // 30s 上限（第 6 次理论 32s；抖动 +20% = 38.4s，仍必须 ≤ 30s）
        Harness.Equal(TimeSpan.FromSeconds(30), policy.DelayFor(6, 0.5), "第 6 次触顶 30s");
        Harness.Equal(TimeSpan.FromSeconds(30), policy.DelayFor(6, 1.0), "抖动后仍不超过 30s");
        Harness.Equal(TimeSpan.FromMilliseconds(24000), policy.DelayFor(6, 0.0), "30s 的 -20% = 24s");
        Harness.Equal(TimeSpan.FromSeconds(30), policy.DelayFor(60, 1.0), "极大次数也不会溢出");

        // 抖动边界（第 1 次：1s ±20%）
        Harness.Equal(TimeSpan.FromMilliseconds(800), policy.DelayFor(1, 0.0), "random=0 → -20%");
        Harness.Equal(TimeSpan.FromMilliseconds(1200), policy.DelayFor(1, 1.0), "random=1 → +20%");
        Harness.Equal(TimeSpan.FromSeconds(1), policy.DelayFor(1, 0.5), "random=0.5 → 零抖动");

        // random 容错：越界夹取、NaN 视为 0.5
        Harness.Equal(policy.DelayFor(1, 1.0), policy.DelayFor(1, 5.0), "random>1 夹到 1");
        Harness.Equal(policy.DelayFor(1, 0.0), policy.DelayFor(1, -3.0), "random<0 夹到 0");
        Harness.Equal(policy.DelayFor(1, 0.5), policy.DelayFor(1, double.NaN), "NaN 视为零抖动");

        // 次数上限
        Harness.False(policy.Schedule(5, 0.5).Exhausted, "第 5 次仍可重连");
        Harness.True(policy.Schedule(6, 0.5).Exhausted, "第 6 次 Exhausted");
        Harness.Equal(TimeSpan.Zero, policy.Schedule(6, 0.5).Delay, "Exhausted 时不再等待");
        Harness.Equal(5, policy.Options.MaxAttempts, "默认自动重试 5 次");

        // 参数校验（不允许悄悄接受错误配置）
        Harness.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectPolicy(new ReconnectPolicyOptions { MaxAttempts = 0 }), "MaxAttempts=0 拒绝");
        Harness.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectPolicy(new ReconnectPolicyOptions { JitterRatio = 0.9 }), "JitterRatio>0.5 拒绝");
        Harness.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectPolicy(new ReconnectPolicyOptions { BaseDelay = TimeSpan.FromMilliseconds(10) }),
            "BaseDelay 过小拒绝");
        Harness.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectPolicy(new ReconnectPolicyOptions
            {
                BaseDelay = TimeSpan.FromSeconds(2),
                MaxDelay = TimeSpan.FromSeconds(1),
            }), "MaxDelay < BaseDelay 拒绝");
        Harness.Throws<ArgumentOutOfRangeException>(
            () => policy.DelayFor(0, 0.5), "attempt 从 1 开始");

        Harness.Pass("Backoff：曲线 / 上限 / 抖动边界 / 次数上限 / 参数校验");
    }
}
