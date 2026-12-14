using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.MonitorChecks;

internal static class EngineChecks
{
    internal static async Task RunAsync()
    {
        await FirstTickSamplesWithoutCpuAsync().ConfigureAwait(false);
        await IntervalGatesRepeatedTicksAsync().ConfigureAwait(false);
        await PauseCancelsInFlightAsync().ConfigureAwait(false);
        await InactiveTabPausesAsync().ConfigureAwait(false);
        await ExecDisabledStopsPermanentlyAsync().ConfigureAwait(false);
        await UnsupportedSessionNeverReadsAsync().ConfigureAwait(false);
        await DisposedSessionIsNotExecDisabledAsync().ConfigureAwait(false);
        await FailureRetriesNextTickAsync().ConfigureAwait(false);
        await StaleSampleIsDroppedAsync().ConfigureAwait(false);
        await SeedFromCacheAsync().ConfigureAwait(false);
        await ManualRefreshBypassesIntervalAsync().ConfigureAwait(false);
        await TabsAreIsolatedAsync().ConfigureAwait(false);
        DisposedSessionsRejectRegister();
        Harness.Pass("MonitorEngine / MonitorTabSessions");
    }

    private static MonitorEngine NewEngine(FakeMonitorSession session, ManualClock clock, int capacity = 60) =>
        new(session, new MonitorEngineOptions { Clock = () => clock.UtcNow, Capacity = capacity });

    private static async Task FirstTickSamplesWithoutCpuAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(Snapshots.Build(Fixtures.Start, 1000, 700, 1000, 500));
        using MonitorEngine engine = NewEngine(session, clock);

        int updated = 0;
        engine.Updated += _ => updated++;

        MonitorEngineOutcome outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Sampled, outcome, "首次 Tick 采样成功");
        Harness.Equal(1, session.Reads, "只读一次");
        Harness.Equal(1, engine.History.Count, "历史 1 点");
        Harness.Equal(1, updated, "Updated 事件一次");
        Harness.Check(engine.LastFrame!.CpuPercent is null, "首次采样 CPU 为 null（不虚报 100%）");
        Harness.Check(engine.LastFrame.DownBytesPerSecond is null, "首次采样速率为 null");
        Harness.Check(!engine.IsPaused, "采样后不是暂停态");
        Harness.Equal(MonitorPollingReason.Active, engine.Reason, "原因 Active");
    }

    private static async Task IntervalGatesRepeatedTicksAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(Snapshots.Build(Fixtures.Start, 1000, 700, 1000, 500));
        using MonitorEngine engine = NewEngine(session, clock);

        await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);

        // 时钟未前进：第二次必须被间隔门控挡住（不读远端）。
        MonitorEngineOutcome throttled = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Throttled, throttled, "未到间隔 → Throttled");
        Harness.Equal(1, session.Reads, "未到间隔不读远端");
        Harness.Equal(1, engine.History.Count, "历史不增长");

        clock.Advance(TimeSpan.FromSeconds(3));
        session.Enqueue(Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 7000, 800));

        MonitorEngineOutcome sampled = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Sampled, sampled, "到点后采样");
        Harness.Equal(2, engine.History.Count, "历史 2 点");
        Harness.Equal(50.0, Math.Round(engine.LastFrame!.CpuPercent!.Value, 6), "CPU 50%");
        Harness.Equal(2000.0, Math.Round(engine.LastFrame.DownBytesPerSecond!.Value, 6), "下行 2000 B/s");
        Harness.Equal(100.0, Math.Round(engine.LastFrame.UpBytesPerSecond!.Value, 6), "上行 100 B/s");
    }

    private static async Task PauseCancelsInFlightAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new() { Gate = new TaskCompletionSource() };
        using MonitorEngine engine = NewEngine(session, clock);

        Task<MonitorEngineOutcome> pending = engine.TickAsync(Fixtures.Active(), CancellationToken.None);
        await Harness.WaitUntilAsync(() => session.Reads == 1, "采样已发起").ConfigureAwait(false);

        engine.Pause();
        MonitorEngineOutcome outcome = await pending.ConfigureAwait(false);

        Harness.Equal(MonitorEngineOutcome.Paused, outcome, "暂停让在途请求以 Paused 结束");
        Harness.Check(session.LastToken.IsCancellationRequested, "取消令牌已传到会话（真实取消，不是放弃等待）");
        Harness.Check(engine.IsPaused, "引擎处于暂停态");
        Harness.Equal(0, engine.History.Count, "取消不产生历史点");
    }

    private static async Task InactiveTabPausesAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0));
        using MonitorEngine engine = NewEngine(session, clock);

        MonitorEngineOutcome outcome = await engine.TickAsync(
            Fixtures.Active() with { IsActiveTab = false }, CancellationToken.None).ConfigureAwait(false);

        Harness.Equal(MonitorEngineOutcome.Paused, outcome, "非激活标签 → Paused");
        Harness.Equal(0, session.Reads, "非激活标签一次都不读远端");
        Harness.Equal(MonitorPollingReason.InactiveTab, engine.Reason, "原因 InactiveTab");
    }

    private static async Task ExecDisabledStopsPermanentlyAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(new InvalidOperationException("此连接已关闭 Exec Channel。"));
        using MonitorEngine engine = NewEngine(session, clock);

        int blocked = 0;
        engine.Blocked += _ => blocked++;

        MonitorEngineOutcome outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Blocked, outcome, "首次 Blocked");
        Harness.Equal(1, session.Reads, "只读一次");
        Harness.Check(engine.IsExecDisabled, "永久降级为 Exec 禁用");
        Harness.Equal(1, blocked, "Blocked 事件触发一次");

        for (int i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
            Harness.Equal(MonitorEngineOutcome.Blocked, outcome, "后续仍 Blocked");
        }

        Harness.Equal(1, session.Reads, "不再访问远端（不无限刷错）");
        Harness.Equal(1, blocked, "Blocked 事件不会重复触发");
        Harness.Equal(0, engine.History.Count, "Blocked 不产生历史点");
    }

    private static async Task UnsupportedSessionNeverReadsAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new(supports: false);
        using MonitorEngine engine = NewEngine(session, clock);

        MonitorEngineOutcome outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Blocked, outcome, "SupportsMonitor=false → Blocked");
        Harness.Equal(0, session.Reads, "一次都不读");
        Harness.Check(engine.IsExecDisabled, "构造时即标记禁用");
    }

    private static async Task DisposedSessionIsNotExecDisabledAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(new ObjectDisposedException("TerminalSession"));
        using MonitorEngine engine = NewEngine(session, clock);

        MonitorEngineOutcome outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Paused, outcome, "会话已释放 → Paused");
        Harness.Check(!engine.IsExecDisabled, "ObjectDisposedException 不能误判为 Exec 禁用");
    }

    private static async Task FailureRetriesNextTickAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(new IOException("boom"));
        using MonitorEngine engine = NewEngine(session, clock);

        int failed = 0;
        engine.Failed += _ => failed++;

        MonitorEngineOutcome outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Failed, outcome, "失败");
        Harness.Equal("boom", engine.LastError, "记录错误文本");
        Harness.Equal(1, failed, "Failed 事件一次");
        Harness.Check(!engine.IsExecDisabled, "普通失败不降级为 Exec 禁用");

        clock.Advance(TimeSpan.FromSeconds(3));
        session.Enqueue(Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 0, 0));
        outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Sampled, outcome, "下一轮恢复");
        Harness.Check(engine.LastError is null, "成功后清空错误");
    }

    private static async Task StaleSampleIsDroppedAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0));
        using MonitorEngine engine = NewEngine(session, clock);

        await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);

        clock.Advance(TimeSpan.FromSeconds(3));
        // Sampled 与上一帧相同（设备时钟未前进 / Core 复用了缓存）。
        session.Enqueue(Snapshots.Build(Fixtures.Start, 1400, 900, 0, 0));
        MonitorEngineOutcome outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);

        Harness.Equal(MonitorEngineOutcome.Stale, outcome, "时间戳不前进 → Stale");
        Harness.Equal(1, engine.History.Count, "Stale 不写历史（与桌面 MonitorPanel.xaml.cs:102 一致）");

        clock.Advance(TimeSpan.FromSeconds(3));
        session.Enqueue(Snapshots.Build(Fixtures.Start.AddSeconds(6), 1400, 900, 0, 0));
        outcome = await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorEngineOutcome.Sampled, outcome, "时间前进后恢复采样");
    }

    private static async Task SeedFromCacheAsync()
    {
        ManualClock clock = new(Fixtures.Start.AddSeconds(1));
        FakeMonitorSession session = new()
        {
            LastSystemSample = Snapshots.Build(Fixtures.Start, 1000, 700, 100, 50, memory: 8L << 30, available: 4L << 30)
        };
        using MonitorEngine engine = NewEngine(session, clock);

        MonitorFrame? seeded = engine.SeedFromCache();
        Harness.Check(seeded is not null, "1 秒前的缓存可用");
        Harness.Check(seeded!.CpuPercent is null, "种子帧没有 CPU（不会虚报）");
        Harness.Equal(50.0, Math.Round(seeded.MemoryPercent!.Value, 6), "种子帧有内存百分比");
        Harness.Equal(0, session.Reads, "种子不读远端");

        // 同一引擎：过期缓存不可用
        clock.Advance(TimeSpan.FromMinutes(10));
        Harness.Check(engine.SeedFromCache() is null, "10 分钟前的缓存不可用（切后台很久后回来）");

        // 未来时间戳（设备时钟回拨）
        session.LastSystemSample = Snapshots.Build(Fixtures.Start.AddHours(1), 1000, 700, 0, 0);
        Harness.Check(engine.SeedFromCache() is null, "未来时间戳不信任");
    }

    private static async Task ManualRefreshBypassesIntervalAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        FakeMonitorSession session = new();
        session.Enqueue(Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0));
        using MonitorEngine engine = NewEngine(session, clock);

        await engine.TickAsync(Fixtures.Active(), CancellationToken.None).ConfigureAwait(false);

        // 时钟不动，手动刷新必须绕过间隔门控。
        clock.Advance(TimeSpan.FromSeconds(1));
        session.Enqueue(Snapshots.Build(Fixtures.Start.AddSeconds(1), 1400, 900, 0, 0));
        MonitorEngineOutcome outcome = await engine.RefreshOnceAsync(CancellationToken.None).ConfigureAwait(false);

        Harness.Equal(MonitorEngineOutcome.Sampled, outcome, "手动刷新不受 3 秒间隔限制");
        Harness.Equal(2, engine.History.Count, "历史 2 点");
    }

    private static void DisposedSessionsRejectRegister()
    {
        // 评审阻断项 2(a) 的纯托管镜像：MonitorHost.Register 与 MonitorTabSessions.Register
        // 都在 lock 内首行检查 disposed；这里断言后者（前者无法在 net10.0 测试里构造，因为要 MAUI）。
        ManualClock clock = new(Fixtures.Start);
        MonitorTabSessions sessions = new(new MonitorEngineOptions { Clock = () => clock.UtcNow });
        sessions.Register("a", "host-a", new FakeMonitorSession());
        sessions.Dispose();

        Harness.Throws<ObjectDisposedException>(
            () => sessions.Register("b", "host-b", new FakeMonitorSession()),
            "Dispose 之后 Register 必须抛 ObjectDisposedException（不产生孤儿引擎）");
        Harness.Equal(0, sessions.Count, "已释放的容器不含任何标签");
    }

    private static async Task TabsAreIsolatedAsync()
    {
        ManualClock clock = new(Fixtures.Start);
        using MonitorTabSessions sessions = new(new MonitorEngineOptions { Clock = () => clock.UtcNow });

        FakeMonitorSession sessionA = new();
        FakeMonitorSession sessionB = new();
        sessionA.Enqueue(Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0));
        sessionB.Enqueue(Snapshots.Build(Fixtures.Start, 2000, 1000, 0, 0));

        MonitorTabSession tabA = sessions.Register("a", "host-a", sessionA);
        MonitorTabSession tabB = sessions.Register("b", "host-b", sessionB);
        Harness.Equal(2, sessions.Count, "两个标签");

        sessions.SetVisible("a", true);
        sessions.SetVisible("b", true);
        sessions.Activate("a");

        MonitorTickReport report = await sessions.TickAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, report.Sampled, "只有激活标签采样");
        Harness.Equal(1, sessionA.Reads, "a 读一次");
        Harness.Equal(0, sessionB.Reads, "b 不读");
        Harness.Equal(1, tabA.History.Count, "a 历史 1 点");
        Harness.Equal(0, tabB.History.Count, "b 历史 0 点");

        clock.Advance(TimeSpan.FromSeconds(3));
        sessionA.Enqueue(Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 0, 0));
        sessionB.Enqueue(Snapshots.Build(Fixtures.Start.AddSeconds(3), 2400, 1200, 0, 0));

        sessions.Activate("b");
        report = await sessions.TickAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, report.Sampled, "切到 b 后只有 b 采样");
        Harness.Equal(1, sessionA.Reads, "a 不再读");
        Harness.Equal(1, sessionB.Reads, "b 读一次");
        Harness.Equal(1, tabA.History.Count, "a 历史不增长（隔离）");
        Harness.Equal(1, tabB.History.Count, "b 历史 1 点");

        // 后台：全部停表
        sessions.SetForeground(false);
        clock.Advance(TimeSpan.FromSeconds(3));
        report = await sessions.TickAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(0, report.Sampled, "后台不采样");
        Harness.Check(report.Tabs.All(item => item.Outcome == MonitorEngineOutcome.Paused), "全部 Paused");
        Harness.Check(!sessions.IsForeground, "前台状态已记录");
        sessions.SetForeground(true);

        // 自动刷新关闭：手动模式
        sessions.SetAutoRefresh("b", false);
        clock.Advance(TimeSpan.FromSeconds(3));
        await sessions.TickAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(MonitorPollingReason.Manual, tabB.Engine.Reason, "关闭自动刷新 → Manual");

        // 蜂窝/省流：策略输入透传
        sessions.SetMeteredNetwork("b", true);
        Harness.Check(tabB.PollingInput(true, true, true).MeteredNetwork, "蜂窝状态透传到策略输入");
        sessions.SetDataSaver("b", true);
        Harness.Check(tabB.PollingInput(true, true, true).DataSaver, "省流状态透传到策略输入");

        // 终止转发
        await tabB.Session.TerminateAsync(Fixtures.Process(230, "sample service"), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, sessionB.Terminations, "TerminateAsync 转发到会话");

        // 关闭一个标签不影响另一个
        sessions.Close("a");
        Harness.Check(sessions.Find("a") is null, "a 已移除");
        Harness.Check(sessions.Find("b") is not null, "b 不受影响");
        Harness.Equal(1, sessions.Count, "只剩 1 个标签");
    }
}
