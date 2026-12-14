// tests/MobileResilience/CoordinatorChecks.cs（新增）
using ApexShell.Mobile.Security.Resilience;
using SshWorkbench.Core;

internal static class CoordinatorChecks
{
    private static readonly DisconnectContext Default = DisconnectContext.Default;
    private static readonly HostIdentity Identity = new("example.test", 22, "ssh-ed25519", "SHA256:new");

    internal static async Task RunAsync()
    {
        await BackoffStopsAfterMaxAttempts();
        await NetworkRecoveryWakesWaitingTab();
        await WakeIsDebouncedPerTab();
        await ManualRetryResetsAttempts();
        await HostKeyMismatchBlocksWithoutRetry();
        await CredentialMissingBlocksWithoutRetry();
        await UserClosedStopsWithoutRetry();
        await SessionEndedStops();
        await NetworkTransitionUpdatesMeteredSink();
        await ForegroundKeepsLiveSessionIdle();
        await SuspendPendingLeavesIdleAlone();
        Harness.Pass("Coordinator：退避 / 唤醒 / 防抖 / 手动复位 / 三类硬拦截 / 后台挂起只挑需要恢复的标签");
    }

    private static async Task BackoffStopsAfterMaxAttempts()
    {
        var delay = new FakeDelay();
        var worker = new RecordingWorker((_, _) => ReconnectAttempt.Failed(DisconnectCause.NetworkDrop));
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        coordinator.Signal("a", new IOException("net"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(
            () => coordinator.GetState("a")?.Status == ReconnectStatus.Exhausted, "自动重连次数用尽");

        Harness.Equal(5, worker.Calls("a"), "恰好自动重试 5 次（不会无限重试）");
        Harness.Sequence(new[]
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16),
        }, delay.Requested, "5 次等待的曲线");
        Harness.Equal(DisconnectCause.NetworkDrop, coordinator.GetState("a")?.Cause, "原因保持 NetworkDrop");
        Harness.Equal(5, coordinator.GetState("a")?.Attempt, "Attempt 停在 MaxAttempts");
    }

    private static async Task NetworkRecoveryWakesWaitingTab()
    {
        var delay = new FakeDelay { Manual = true };
        var worker = new RecordingWorker((_, attempt) =>
            attempt == 1 ? ReconnectAttempt.Failed(DisconnectCause.NetworkDrop) : ReconnectAttempt.Success);
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        coordinator.Signal("a", new IOException("net"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(
            () => coordinator.GetState("a")?.Status == ReconnectStatus.Waiting && delay.Count == 1,
            "进入第一次退避等待");
        Harness.Equal(0, worker.Calls("a"), "退避未到期前不重连");

        // 离线 → 在线：必须**不等到期**就唤醒（检测器初始状态是 Offline，所以第一次 online 就是 CameOnline）
        NetworkTransition online = coordinator.ApplyNetwork(new NetworkStateSnapshot(true, NetworkKind.Wifi, false, 2));
        Harness.Equal(NetworkTransition.CameOnline, online, "识别为网络恢复");

        await Harness.WaitUntilAsync(() => worker.Calls("a") == 1, "网络恢复后立即执行第 1 次尝试");
        await Harness.WaitUntilAsync(() => delay.Count == 2, "失败后进入第二次退避");
        delay.ReleaseAll();
        await Harness.WaitUntilAsync(() => coordinator.GetState("a")?.Status == ReconnectStatus.Idle, "第 2 次尝试成功");
        Harness.Equal(0, coordinator.GetState("a")?.Attempt, "成功后次数复位");
        // 第一次退避的 delay 任务仍在 fake 的挂起列表里（它被 WhenAny 丢弃，但 TCS 未被取消）：
        // 这里显式放行，避免它在测试结束时仍挂着（不影响生产——生产的 Task.Delay 会自己到期）。
        _ = delay.ReleaseAll();
    }

    private static async Task WakeIsDebouncedPerTab()
    {
        long now = 1000;
        var delay = new FakeDelay { Manual = true };
        var worker = new RecordingWorker((_, _) => ReconnectAttempt.Failed(DisconnectCause.NetworkDrop));
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => now);

        coordinator.Signal("a", new IOException("net"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(() => coordinator.GetState("a")?.Status == ReconnectStatus.Waiting, "进入退避");

        // 第一次恢复：唤醒
        coordinator.ApplyNetwork(new NetworkStateSnapshot(true, NetworkKind.Wifi, false, now));
        await Harness.WaitUntilAsync(() => worker.Calls("a") == 1, "第一次恢复唤醒");
        await Harness.WaitUntilAsync(() => delay.Count == 2, "失败后再等待");

        // 防抖窗口内（now 未变）再抖动一次：不得重复唤醒
        coordinator.ApplyNetwork(new NetworkStateSnapshot(false, NetworkKind.None, false, now));
        coordinator.ApplyNetwork(new NetworkStateSnapshot(true, NetworkKind.Wifi, false, now));
        await Task.Delay(30).ConfigureAwait(false);
        Harness.Equal(1, worker.Calls("a"), "750ms 防抖窗口内不重复唤醒");

        // 窗口过后（now+2000）再恢复：唤醒
        now = 3000;
        coordinator.ApplyNetwork(new NetworkStateSnapshot(false, NetworkKind.None, false, now));
        coordinator.ApplyNetwork(new NetworkStateSnapshot(true, NetworkKind.Cellular, true, now));
        await Harness.WaitUntilAsync(() => worker.Calls("a") == 2, "防抖窗口过后再次唤醒");
    }

    private static async Task ManualRetryResetsAttempts()
    {
        var delay = new FakeDelay { Manual = true };
        var worker = new RecordingWorker((_, _) => ReconnectAttempt.Failed(DisconnectCause.NetworkDrop));
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        coordinator.Signal("a", new IOException("net"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(() => delay.Count == 1, "第一次退避");
        delay.ReleaseAll();
        await Harness.WaitUntilAsync(() => worker.Calls("a") == 1, "第一次失败");
        await Harness.WaitUntilAsync(() => delay.Count == 2, "第二次退避");

        Task manual = coordinator.TriggerManualAsync("a", CancellationToken.None);
        // 复位必须在**唤醒后立刻**断言：循环一旦推进，Attempt 会被下一次自增覆盖。
        Harness.Equal(0, coordinator.GetState("a")?.Attempt, "次数已复位（手动重连不计入自动次数）");
        await Harness.WaitUntilAsync(() => worker.Calls("a") == 2, "手动重连不再等退避（跳过剩余延迟）");
        // 手动入口返回的是当前循环任务（它还会继续到次数用尽），这里只断言它确实在跑。
        Harness.True(manual is not null, "手动入口返回了循环任务");
    }

    private static async Task HostKeyMismatchBlocksWithoutRetry()
    {
        var delay = new FakeDelay();
        var worker = new RecordingWorker();
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        var actions = new List<(string TabId, DisconnectCause Cause)>();
        coordinator.NeedsUserAction += (tabId, cause, _) => actions.Add((tabId, cause));

        coordinator.Signal("a", new HostPinException(Identity, "SHA256:old"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(() => coordinator.GetState("a")?.Status == ReconnectStatus.Blocked, "指纹变化 → Blocked");

        Harness.Equal(0, worker.Calls("a"), "指纹变化绝不自动重连");
        Harness.Equal(0, delay.Count, "不进入任何退避等待");
        Harness.Equal(DisconnectCause.HostKeyMismatch, coordinator.GetState("a")?.Cause, "原因 = HostKeyMismatch");
        Harness.Sequence(new[] { ("a", DisconnectCause.HostKeyMismatch) }, actions, "通知 UI 需要人工确认");
    }

    private static async Task CredentialMissingBlocksWithoutRetry()
    {
        var delay = new FakeDelay();
        var worker = new RecordingWorker();
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        coordinator.Signal("a", new IOException("reset"),
            new DisconnectContext(false, CredentialAvailable: false, false, false), CancellationToken.None);
        await Harness.WaitUntilAsync(() => coordinator.GetState("a")?.Status == ReconnectStatus.Blocked, "凭据缺失 → Blocked");

        Harness.Equal(0, worker.Calls("a"), "凭据缺失绝不盲目重试");
        Harness.Equal(0, delay.Count, "不进入退避");
        Harness.Equal(DisconnectCause.AuthOrCredentialMissing, coordinator.GetState("a")?.Cause, "原因正确");
    }

    private static async Task UserClosedStopsWithoutRetry()
    {
        var delay = new FakeDelay();
        var worker = new RecordingWorker();
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        coordinator.Signal("a", new IOException("x"),
            new DisconnectContext(UserRequested: true, true, false, false), CancellationToken.None);
        Harness.Equal(ReconnectStatus.Stopped, coordinator.GetState("a")?.Status, "用户主动 → Stopped");
        Harness.Equal(0, worker.Calls("a"), "用户主动断线不重连");

        coordinator.Signal("a", new OperationCanceledException(), Default, CancellationToken.None);
        await Task.Delay(20).ConfigureAwait(false);
        Harness.Equal(0, worker.Calls("a"), "Canceled 也不重连");
    }

    private static async Task SessionEndedStops()
    {
        var delay = new FakeDelay();
        var worker = new RecordingWorker();
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        coordinator.Signal("a", null, new DisconnectContext(false, true, SessionEndedNormally: true, false),
            CancellationToken.None);
        Harness.Equal(ReconnectStatus.Stopped, coordinator.GetState("a")?.Status, "正常结束 → Stopped（exit 不会自动登录回去）");
        Harness.Equal(0, worker.Calls("a"), "正常结束不重连");
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async Task NetworkTransitionUpdatesMeteredSink()
    {
        var seen = new List<bool>();
        var sink = new RecordingMeteredSink(seen.Add);
        var worker = new RecordingWorker();
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: new FakeDelay().DelayAsync, random: () => 0.5, tick: () => 0,
            metered: sink);

        coordinator.ApplyNetwork(new NetworkStateSnapshot(true, NetworkKind.Wifi, false, 1));
        coordinator.ApplyNetwork(new NetworkStateSnapshot(true, NetworkKind.Cellular, true, 2));
        coordinator.ApplyNetwork(new NetworkStateSnapshot(false, NetworkKind.None, false, 3));

        Harness.Sequence(new[] { false, true, false }, seen, "蜂窝 → 计量 true；离线 → 计量 false");
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// 评审阻断项 2 的回归：一个"正在退避"的标签被后台挂起后，回前台发现会话其实一直活着
    /// （Android 前台服务 + TCP 未断）→ <see cref="SessionReconnectCoordinator.ResumeConnected"/>
    /// 复位为 Idle，**不重连、不弹密码框**（即使内存里的手动密码已被清）。
    /// </summary>
    private static async Task ForegroundKeepsLiveSessionIdle()
    {
        var delay = new FakeDelay { Manual = true };
        var worker = new RecordingWorker((_, _) => ReconnectAttempt.Failed(DisconnectCause.NetworkDrop));
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        var userActions = new List<(string TabId, DisconnectCause Cause)>();
        coordinator.NeedsUserAction += (tabId, cause, _) => userActions.Add((tabId, cause));

        coordinator.Signal("a", new IOException("net"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(() => coordinator.GetState("a")?.Status == ReconnectStatus.Waiting, "进入退避");

        IReadOnlyList<string> pending = coordinator.SuspendPendingForBackground();
        Harness.Sequence(new[] { "a" }, pending, "进后台只挂起'需要恢复'的标签");

        // 回前台：会话其实还活着（这是 Android 前台服务下的常态）
        coordinator.ResumeConnected("a");
        Harness.Equal(ReconnectStatus.Idle, coordinator.GetState("a")?.Status, "活会话复位为 Idle");
        Harness.Equal(0, coordinator.GetState("a")?.Attempt, "次数复位");

        delay.ReleaseAll();
        await Task.Delay(50).ConfigureAwait(false);
        Harness.Equal(0, worker.Calls("a"), "活会话不发起重连");
        Harness.Equal(0, userActions.Count, "活会话不弹密码框（无端重新登录 = 评审阻断项 2）");
    }

    /// <summary>进后台时已连接的标签（Idle）不应被 Stop（否则制造一次假断线）。</summary>
    private static async Task SuspendPendingLeavesIdleAlone()
    {
        var delay = new FakeDelay { Manual = true };
        var worker = new RecordingWorker((_, _) => ReconnectAttempt.Failed(DisconnectCause.NetworkDrop));
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        coordinator.ResumeConnected("live");                 // 已连接会话（记录为 Idle）
        coordinator.Signal("blocked", new HostPinException(Identity, "SHA256:old"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(
            () => coordinator.GetState("blocked")?.Status == ReconnectStatus.Blocked, "指纹变化 → Blocked");
        coordinator.Signal("waiting", new IOException("net"), Default, CancellationToken.None);
        await Harness.WaitUntilAsync(
            () => coordinator.GetState("waiting")?.Status == ReconnectStatus.Waiting, "进入退避");

        IReadOnlyList<string> pending = coordinator.SuspendPendingForBackground();
        Harness.Sequence(new[] { "waiting" }, pending, "只有'正在拨号'的标签被挂起");
        Harness.Equal(ReconnectStatus.Idle, coordinator.GetState("live")?.Status, "已连接的标签保持 Idle");
        Harness.Equal(0, worker.Calls("live"), "已连接的标签从未被重连");
        Harness.Equal(ReconnectStatus.Blocked, coordinator.GetState("blocked")?.Status,
            "指纹阻断在后台保持 Blocked（前后台切换不得把它降级成'自动重试一次'）");
    }

    private sealed class RecordingMeteredSink(Action<bool> record) : IMeteredNetworkSink
    {
        public void OnMeteredNetworkChanged(bool metered) => record(metered);
    }
}
