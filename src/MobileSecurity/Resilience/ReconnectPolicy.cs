// src/MobileSecurity/Resilience/ReconnectPolicy.cs（新增）
namespace ApexShell.Mobile.Security.Resilience;

/// <summary>
/// 退避参数。全部是 <c>init</c> 属性，便于测试用不同曲线断言；生产只用 <see cref="Default"/>。
/// </summary>
public sealed record ReconnectPolicyOptions
{
    public static ReconnectPolicyOptions Default { get; } = new();

    /// <summary>第 1 次重试的基准延迟。</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>指数因子。</summary>
    public double Factor { get; init; } = 2;

    /// <summary>单次等待的硬上限（抖动后也不会超过它）。</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>对称抖动比例：<c>JitterRatio=0.2</c> ⇒ ±20%。</summary>
    public double JitterRatio { get; init; } = 0.2;

    /// <summary>自动重连次数上限（用尽后进入 <see cref="ReconnectStatus.Exhausted"/>，只能手动重连）。</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>网络恢复唤醒的防抖窗口（避免 Wi-Fi/蜂窝抖动导致连环重连）。</summary>
    public TimeSpan WakeDebounce { get; init; } = TimeSpan.FromMilliseconds(750);
}

/// <summary>一次重试的计划：次数、等待时长、是否已用尽。</summary>
public readonly record struct ReconnectSchedule(int Attempt, TimeSpan Delay, bool Exhausted);

/// <summary>
/// 指数退避 + 有界抖动。<b>纯函数</b>：所有时间/随机都由参数给出，因此
/// <c>tests/MobileResilience</c> 可以逐毫秒断言（§3.4）。
/// </summary>
public sealed class ReconnectPolicy
{
    public ReconnectPolicy(ReconnectPolicyOptions? options = null)
    {
        Options = options ?? ReconnectPolicyOptions.Default;
        double baseMs = Options.BaseDelay.TotalMilliseconds;
        if (baseMs is < 100 or > 600_000)
            throw new ArgumentOutOfRangeException(nameof(options), baseMs, "BaseDelay 必须在 100ms 到 10 分钟之间。");
        if (Options.Factor is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(options), Options.Factor, "Factor 必须在 1 到 10 之间。");
        if (Options.MaxDelay < Options.BaseDelay)
            throw new ArgumentOutOfRangeException(nameof(options), Options.MaxDelay, "MaxDelay 不得小于 BaseDelay。");
        if (Options.MaxDelay > TimeSpan.FromMinutes(30))
            throw new ArgumentOutOfRangeException(nameof(options), Options.MaxDelay, "MaxDelay 不得超过 30 分钟。");
        if (Options.JitterRatio is < 0 or > 0.5)
            throw new ArgumentOutOfRangeException(nameof(options), Options.JitterRatio, "JitterRatio 必须在 0 到 0.5 之间。");
        if (Options.MaxAttempts is < 1 or > 20)
            throw new ArgumentOutOfRangeException(nameof(options), Options.MaxAttempts, "MaxAttempts 必须在 1 到 20 之间。");
        if (Options.WakeDebounce < TimeSpan.Zero || Options.WakeDebounce > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(options), Options.WakeDebounce, "WakeDebounce 必须在 0 到 10 秒之间。");
    }

    public ReconnectPolicyOptions Options { get; }

    /// <summary>
    /// 第 <paramref name="attempt"/> 次（**从 1 开始**）重试的等待时长。
    /// <paramref name="randomUnit"/> 是 <c>[0,1]</c> 的随机数（注入以便确定性测试）；
    /// <c>0.5</c> 表示零抖动，<c>0</c> 表示 −JitterRatio，<c>1</c> 表示 +JitterRatio。
    /// </summary>
    public TimeSpan DelayFor(int attempt, double randomUnit)
    {
        if (attempt < 1) throw new ArgumentOutOfRangeException(nameof(attempt), attempt, "重连次数从 1 开始。");

        double random = double.IsNaN(randomUnit) ? 0.5 : Math.Clamp(randomUnit, 0, 1);
        double raw = Options.BaseDelay.TotalMilliseconds * Math.Pow(Options.Factor, attempt - 1);
        raw = Math.Min(raw, Options.MaxDelay.TotalMilliseconds);

        double factor = 1 + ((random - 0.5) * 2 * Options.JitterRatio);
        double jittered = raw * factor;

        // 抖动后仍不允许越过 MaxDelay —— 这是"有界抖动"的界。
        double capped = Math.Min(jittered, Options.MaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Max(1, capped));
    }

    /// <summary>计划一次重试；超过 <see cref="ReconnectPolicyOptions.MaxAttempts"/> 时返回 <c>Exhausted</c>。</summary>
    public ReconnectSchedule Schedule(int attempt, double randomUnit)
    {
        if (attempt < 1) throw new ArgumentOutOfRangeException(nameof(attempt), attempt, "重连次数从 1 开始。");
        if (attempt > Options.MaxAttempts) return new ReconnectSchedule(attempt, TimeSpan.Zero, true);
        return new ReconnectSchedule(attempt, DelayFor(attempt, randomUnit), false);
    }
}
