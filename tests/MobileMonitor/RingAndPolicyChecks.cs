using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.MonitorChecks;

internal static class RingAndPolicyChecks
{
    internal static async Task RunAsync()
    {
        RingKeepsFixedCapacity();
        RingRejectsInvalidCapacity();
        RingResetClears();
        await RingIsThreadSafeAsync().ConfigureAwait(false);
        PolicyDecidesActive();
        PolicyStopsEverywhere();
        PolicyAdaptsInterval();
        PolicyClampsInterval();
        Harness.Pass("MonitorHistoryRing / MonitorPollingPolicy");
    }

    private static void RingKeepsFixedCapacity()
    {
        MonitorHistoryRing ring = new(3);
        for (int i = 0; i < 5; i++)
            ring.Append(new MonitorPoint(Fixtures.Start.AddSeconds(i), i, i, i, i));

        Harness.Equal(3, ring.Capacity, "容量固定为 3");
        Harness.Equal(3, ring.Count, "写入 5 点后仍是 3 点");
        Harness.Sequence(new double?[] { 2, 3, 4 }, ring.Snapshot().Select(point => point.CpuPercent), "保留最后 3 点且顺序正确");
        Harness.Equal(4.0, ring.Latest!.Value.CpuPercent, "Latest = 最新点");

        // 默认容量 60：写 100 点也不增长
        MonitorHistoryRing standard = new();
        for (int i = 0; i < 100; i++) standard.Append(new MonitorPoint(Fixtures.Start.AddSeconds(i), i, i, i, i));
        Harness.Equal(60, standard.Count, "默认容量 60");
        Harness.Equal(60, standard.Snapshot().Length, "快照长度 = 容量（内存不随运行时长增长）");
        Harness.Equal(99.0, standard.Latest!.Value.CpuPercent, "最新点是最末写入的");
    }

    private static void RingRejectsInvalidCapacity()
    {
        Harness.Throws<ArgumentOutOfRangeException>(() => new MonitorHistoryRing(1), "容量 1 拒绝");
        Harness.Throws<ArgumentOutOfRangeException>(() => new MonitorHistoryRing(0), "容量 0 拒绝");
        Harness.Throws<ArgumentOutOfRangeException>(() => new MonitorHistoryRing(2048), "容量 2048 拒绝");
        Harness.Check(new MonitorHistoryRing(MonitorHistoryRing.MinCapacity).Capacity == 2, "容量 2 允许");
        Harness.Check(new MonitorHistoryRing(MonitorHistoryRing.MaxCapacity).Capacity == 1024, "容量 1024 允许");
    }

    private static void RingResetClears()
    {
        MonitorHistoryRing ring = new(4);
        ring.Append(new MonitorPoint(Fixtures.Start, 1, 1, 1, 1));
        ring.Reset();

        Harness.Equal(0, ring.Count, "Reset 后 Count = 0");
        Harness.Check(ring.Latest is null, "Reset 后 Latest 为 null");
        Harness.Equal(0, ring.Snapshot().Length, "Reset 后快照为空");
        Harness.Equal(4, ring.Capacity, "Reset 不改容量");

        ring.Append(new MonitorPoint(Fixtures.Start.AddSeconds(1), 9, 9, 9, 9));
        Harness.Equal(9.0, ring.Latest!.Value.CpuPercent, "Reset 后可继续写入");
    }

    private static async Task RingIsThreadSafeAsync()
    {
        MonitorHistoryRing ring = new(60);
        Task[] workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
                ring.Append(new MonitorPoint(Fixtures.Start.AddSeconds(i), worker, worker, worker, worker));
        })).ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        Harness.Equal(60, ring.Count, "并发写入后仍固定 60 点（无异常、无泄漏）");
        Harness.Equal(60, ring.Snapshot().Length, "并发快照长度正确");
    }

    private static void PolicyDecidesActive()
    {
        MonitorPollingDecision decision = MonitorPollingPolicy.Decide(Fixtures.Active());
        Harness.Check(decision.ShouldPoll, "激活 + 可见 + 前台 + 亮屏 → 采样");
        Harness.Equal(MonitorPollingPolicy.NormalInterval, decision.Interval, "正常间隔 3 秒（与桌面一致）");
        Harness.Equal(MonitorPollingReason.Active, decision.Reason, "原因 Active");
        Harness.Equal("自动刷新中", decision.Describe(), "文案");
    }

    private static void PolicyStopsEverywhere()
    {
        AssertStop(Fixtures.Active() with { PanelVisible = false }, MonitorPollingReason.PanelHidden, "面板不可见");
        AssertStop(Fixtures.Active() with { IsActiveTab = false }, MonitorPollingReason.InactiveTab, "非激活标签");
        AssertStop(Fixtures.Active() with { IsForeground = false }, MonitorPollingReason.Background, "App 在后台");
        AssertStop(Fixtures.Active() with { ScreenOn = false }, MonitorPollingReason.ScreenOff, "屏幕关闭");
        AssertStop(Fixtures.Active() with { ExecChannelDisabled = true }, MonitorPollingReason.ExecChannelDisabled, "Exec Channel 禁用");
        AssertStop(Fixtures.Active() with { AutoRefreshEnabled = false }, MonitorPollingReason.Manual, "手动刷新");

        // 判定优先级：Exec 禁用 > 后台（两个同时成立时给用户"去开 Exec"的指引，而不是"App 在后台"）
        MonitorPollingDecision both = MonitorPollingPolicy.Decide(
            Fixtures.Active() with { IsForeground = false, ExecChannelDisabled = true });
        Harness.Equal(MonitorPollingReason.ExecChannelDisabled, both.Reason, "Exec 判定优先于后台");
        Harness.Check(!both.ShouldPoll, "两个条件都不采样");
    }

    private static void AssertStop(MonitorPollingInput input, MonitorPollingReason expected, string message)
    {
        MonitorPollingDecision decision = MonitorPollingPolicy.Decide(input);
        Harness.Check(!decision.ShouldPoll, message + " → 不采样");
        Harness.Equal(expected, decision.Reason, message + " → 原因正确");
        Harness.Equal(Timeout.InfiniteTimeSpan, decision.Interval, message + " → 间隔无限（停表）");
    }

    private static void PolicyAdaptsInterval()
    {
        Harness.Equal(MonitorPollingPolicy.ConstrainedInterval,
            MonitorPollingPolicy.Decide(Fixtures.Active() with { MeteredNetwork = true }).Interval,
            "蜂窝网 8 秒");
        Harness.Equal(MonitorPollingPolicy.ConstrainedInterval,
            MonitorPollingPolicy.Decide(Fixtures.Active() with { DataSaver = true }).Interval,
            "省流模式 8 秒");
        Harness.Equal(TimeSpan.FromSeconds(3),
            MonitorPollingPolicy.Decide(Fixtures.Active()).Interval,
            "Wi-Fi + 非省流 3 秒");
    }

    private static void PolicyClampsInterval()
    {
        Harness.Equal(MonitorPollingPolicy.MinInterval, MonitorPollingPolicy.Clamp(TimeSpan.Zero), "0 → 1 秒");
        Harness.Equal(MonitorPollingPolicy.MinInterval, MonitorPollingPolicy.Clamp(TimeSpan.FromMilliseconds(100)), "100 ms → 1 秒");
        Harness.Equal(MonitorPollingPolicy.MaxInterval, MonitorPollingPolicy.Clamp(TimeSpan.FromMinutes(5)), "5 分钟 → 30 秒");
        Harness.Equal(TimeSpan.FromSeconds(8), MonitorPollingPolicy.Clamp(TimeSpan.FromSeconds(8)), "区间内原样返回");
    }
}
