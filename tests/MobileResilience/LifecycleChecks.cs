// tests/MobileResilience/LifecycleChecks.cs（新增）
using ApexShell.Mobile.Security.Resilience;

internal static class LifecycleChecks
{
    internal static async Task RunAsync()
    {
        Plans();
        ForegroundPolicyMatrix();
        await BackgroundWithKeepAlive();
        await BackgroundWithoutKeepAlive();
        await ForegroundResumes();
        await NetworkAndScreen();
        await MemoryPressureOnMainThread();
        await MemoryPressureOffMainThread();
        Harness.Pass("Lifecycle：有/无保活分支 / 回前台三态 / 幂等 / 监控与屏幕 / 内存压力主线程与封送");
    }

    private static void Plans()
    {
        BackgroundPlan keep = LifecyclePlanner.PlanBackground(keepAliveSupported: true, transferring: true);
        Harness.True(keep.KeepTransfers, "有保活 + 有传输 → 保持");
        Harness.False(keep.AbortTransfers, "有保活 → 不中止");
        Harness.False(keep.FlushTransfers, "有保活 → 不刷盘");
        Harness.True(keep.StopMonitor && keep.SuspendTerminals && keep.SuspendReconnect, "其余动作照常");

        BackgroundPlan ios = LifecyclePlanner.PlanBackground(keepAliveSupported: false, transferring: true);
        Harness.False(ios.KeepTransfers, "无保活 → 不保持");
        Harness.True(ios.AbortTransfers, "无保活 → 中止");
        Harness.True(ios.FlushTransfers, "无保活 → 短时刷盘清理");

        BackgroundPlan idle = LifecyclePlanner.PlanBackground(keepAliveSupported: false, transferring: false);
        Harness.False(idle.AbortTransfers, "没有传输时不需要 abort");
        Harness.False(idle.FlushTransfers, "没有传输时不需要刷盘");

        Harness.True(LifecyclePlanner.PlanForeground(credentialAvailable: true).ReconnectBackgroundTabs, "有凭据 → 允许回前台重连");
        Harness.False(LifecyclePlanner.PlanForeground(credentialAvailable: false).ReconnectBackgroundTabs, "无凭据 → 不自动重连");
    }

    /// <summary>
    /// 回前台的单标签决策矩阵（评审阻断项 2）。"connected 优先"是核心：
    /// 活会话永远不弹密码框、不重连，即使内存凭据已被切后台清掉。
    /// </summary>
    private static void ForegroundPolicyMatrix()
    {
        Harness.Equal(ForegroundTabAction.MarkIdle,
            ForegroundTabPolicy.Decide(connected: true, suspendedForReconnect: true, credentialAvailable: false),
            "活会话 + 无凭据 → MarkIdle（不弹密码框）");
        Harness.Equal(ForegroundTabAction.MarkIdle,
            ForegroundTabPolicy.Decide(connected: true, suspendedForReconnect: false, credentialAvailable: false),
            "活会话优先于'是否挂起过'");
        Harness.Equal(ForegroundTabAction.LeaveAlone,
            ForegroundTabPolicy.Decide(connected: false, suspendedForReconnect: false, credentialAvailable: true),
            "没断过、也没挂起过 → 什么都不做");
        Harness.Equal(ForegroundTabAction.Reconnect,
            ForegroundTabPolicy.Decide(connected: false, suspendedForReconnect: true, credentialAvailable: true),
            "断过 + 有凭据 → 立即重连");
        Harness.Equal(ForegroundTabAction.RequireCredentials,
            ForegroundTabPolicy.Decide(connected: false, suspendedForReconnect: true, credentialAvailable: false),
            "断过 + 无凭据 → 要一次密码");
    }

    private static AppLifecycleCoordinator Create(
        RecordingTerminalPort terminal,
        RecordingMonitorPort monitor,
        RecordingSftpPort sftp,
        RecordingCredentialBoundary credentials,
        RecordingReconnectGate gate,
        IUiDispatcher dispatcher) =>
        new(terminal, monitor, sftp, credentials, gate, dispatcher);

    private static async Task BackgroundWithKeepAlive()
    {
        var terminal = new RecordingTerminalPort();
        var monitor = new RecordingMonitorPort();
        var sftp = new RecordingSftpPort { KeepAliveSupported = true, IsTransferring = true };
        var credentials = new RecordingCredentialBoundary();
        var gate = new RecordingReconnectGate();
        AppLifecycleCoordinator coordinator = Create(terminal, monitor, sftp, credentials, gate, new InlineDispatcher());

        await coordinator.EnterBackgroundAsync(CancellationToken.None);

        Harness.Sequence(new[] { "foreground:False" }, monitor.Calls, "监控立即停表");
        Harness.Sequence(new[] { "suspend" }, terminal.Calls, "终端停推流");
        Harness.Equal(0, sftp.Aborts, "有前台服务 → 不中止传输");
        Harness.Equal(0, sftp.Flushes, "有前台服务 → 不做短时收尾");
        Harness.Equal(1, credentials.Clears, "释放会话级明文");
        Harness.Equal(1, gate.Suspends, "暂停自动重连");
        Harness.False(coordinator.IsForeground, "状态已进后台");

        // 幂等：Window.Stopped + Application.OnSleep 双路
        await coordinator.EnterBackgroundAsync(CancellationToken.None);
        Harness.Equal(1, credentials.Clears, "重复调用不重复清凭据");
        Harness.Equal(1, gate.Suspends, "重复调用不重复暂停");
    }

    private static async Task BackgroundWithoutKeepAlive()
    {
        var terminal = new RecordingTerminalPort();
        var monitor = new RecordingMonitorPort();
        var sftp = new RecordingSftpPort { KeepAliveSupported = false, IsTransferring = true };
        var credentials = new RecordingCredentialBoundary();
        var gate = new RecordingReconnectGate();
        AppLifecycleCoordinator coordinator = Create(terminal, monitor, sftp, credentials, gate, new InlineDispatcher());

        await coordinator.EnterBackgroundAsync(CancellationToken.None);

        Harness.Equal(1, sftp.Aborts, "无保活 → 中止传输");
        Harness.Equal(1, sftp.Flushes, "无保活 → 短时收尾");
        Harness.Sequence(new[] { "abort", "flush" }, sftp.Calls, "先中止再刷盘（顺序不可交换）");
        Harness.Equal(1, credentials.Clears, "凭据仍然要清");
    }

    private static async Task ForegroundResumes()
    {
        var terminal = new RecordingTerminalPort();
        var monitor = new RecordingMonitorPort();
        var sftp = new RecordingSftpPort();
        var credentials = new RecordingCredentialBoundary { CanReconnect = tabId => tabId == "a" };
        var gate = new RecordingReconnectGate();
        AppLifecycleCoordinator coordinator = Create(terminal, monitor, sftp, credentials, gate, new InlineDispatcher());

        await coordinator.EnterBackgroundAsync(CancellationToken.None);
        await coordinator.EnterForegroundAsync(CancellationToken.None);

        Harness.True(coordinator.IsForeground, "回到前台");
        Harness.Sequence(new[] { "screen:True", "foreground:True", "metered:False" }, monitor.Calls.Skip(1).ToArray(),
            "回前台恢复监控/屏幕/计量");
        Harness.Sequence(new[] { "suspend", "resume" }, terminal.Calls, "终端恢复活跃标签");
        Harness.Equal(1, gate.Resumes, "放开重连闸门");
        Harness.NotEqual(null, gate.Policy, "闸门拿到'能否无提示重连'的判定委托");
        Harness.True(gate.Policy!("a"), "已保存凭据的标签可自动重连");
        Harness.False(gate.Policy!("b"), "没保存凭据的标签不可");
    }

    private static async Task NetworkAndScreen()
    {
        var monitor = new RecordingMonitorPort();
        AppLifecycleCoordinator coordinator = Create(new RecordingTerminalPort(), monitor,
            new RecordingSftpPort(), new RecordingCredentialBoundary(), new RecordingReconnectGate(),
            new InlineDispatcher());

        coordinator.SetScreenOn(false);
        coordinator.SetNetwork(new NetworkStateSnapshot(true, NetworkKind.Cellular, true, 1));
        coordinator.SetNetwork(new NetworkStateSnapshot(true, NetworkKind.Cellular, true, 2));   // 重复不重复通知

        Harness.Sequence(new[] { "screen:False", "metered:True" }, monitor.Calls, "熄屏 + 蜂窝 → 只通知一次");
        Harness.True(coordinator.Snapshot.MeteredNetwork, "快照记录计量网络");
        Harness.False(coordinator.IsScreenOn, "快照记录熄屏");
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async Task MemoryPressureOnMainThread()
    {
        var terminal = new RecordingTerminalPort();
        var dispatcher = new InlineDispatcher { MainThread = true };
        var coordinator = Create(terminal, new RecordingMonitorPort(), new RecordingSftpPort(),
            new RecordingCredentialBoundary(), new RecordingReconnectGate(), dispatcher);

        MemoryPressureDecision decision = coordinator.OnMemoryPressure(
            MemoryPressureLevel.Critical, "a", new[] { "a", "b" }, new[] { "a", "b" });

        Harness.Equal(0, dispatcher.Posted.Count, "主线程直接执行，不封送");
        Harness.Sequence(new[] { "evict:b" }, terminal.Calls, "驱逐非激活视图");
        Harness.Equal(1, terminal.Trims.Count, "收缩一个标签");
        Harness.Equal(("b", 128 * 1024), terminal.Trims[0], "b 收到 128KB");
        Harness.Equal(MemoryPressureLevel.Critical, coordinator.Pressure, "压力级别已记录");
        Harness.Equal(1, decision.EvictViews.Count, "决策里只有 1 个驱逐目标");
        Harness.Equal(1, decision.HistoryBudgetBytes.Count, "决策里只有 1 个收缩目标（活跃标签不在其中）");
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async Task MemoryPressureOffMainThread()
    {
        var terminal = new RecordingTerminalPort();
        var dispatcher = new InlineDispatcher { MainThread = false };
        var coordinator = Create(terminal, new RecordingMonitorPort(), new RecordingSftpPort(),
            new RecordingCredentialBoundary(), new RecordingReconnectGate(), dispatcher);

        coordinator.OnMemoryPressure(MemoryPressureLevel.Moderate, "a", new[] { "a", "b" }, new[] { "a", "b" });
        Harness.Equal(0, terminal.Calls.Count, "非主线程不直接碰视图");
        Harness.Equal(1, dispatcher.Posted.Count, "封送到主线程");

        dispatcher.Posted[0]();
        Harness.Sequence(new[] { "evict:b" }, terminal.Calls, "主线程执行时驱逐");
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
