// tests/MobileResilience/IsolationChecks.cs（新增）
using ApexShell.Mobile.Security.Resilience;

internal static class IsolationChecks
{
    internal static async Task RunAsync()
    {
        var delay = new FakeDelay { Manual = true };
        var worker = new RecordingWorker((tabId, attempt) => tabId switch
        {
            "a" => ReconnectAttempt.Failed(DisconnectCause.NetworkDrop),
            "b" => ReconnectAttempt.Success,
            "c" => attempt == 1 ? ReconnectAttempt.Failed(DisconnectCause.NetworkDrop) : ReconnectAttempt.Success,
            _ => ReconnectAttempt.Success,
        });
        var coordinator = new SessionReconnectCoordinator(
            worker, new ReconnectPolicy(), delay: delay.DelayAsync, random: () => 0.5, tick: () => 0);

        string[] tabs = ["a", "b", "c"];
        foreach (string tabId in tabs)
            coordinator.Signal(tabId, new IOException("net"), DisconnectContext.Default, CancellationToken.None);

        Task settled = Task.WhenAll(tabs.Select(coordinator.WhenSettledAsync).ToArray());
        await Harness.WaitUntilAsync(() =>
        {
            delay.ReleaseAll();
            return settled.IsCompleted;
        }, "三个标签并发推进到各自终态", 8000);
        await settled.ConfigureAwait(false);

        Harness.Equal(ReconnectStatus.Exhausted, coordinator.GetState("a")?.Status, "a 次数用尽");
        Harness.Equal(5, worker.Calls("a"), "a 独立重试 5 次");
        Harness.Equal(ReconnectStatus.Idle, coordinator.GetState("b")?.Status, "b 一次成功");
        Harness.Equal(1, worker.Calls("b"), "b 不受 a 的影响");
        Harness.Equal(2, worker.Calls("c"), "c 两次成功（第二次才成功）");
        Harness.Equal(0, coordinator.GetState("c")?.Attempt, "c 成功后次数复位");

        // 关闭一个标签只影响它自己
        coordinator.Forget("c");
        Harness.True(coordinator.GetState("c") is null, "Forget 后没有残留状态");
        Harness.True(coordinator.GetState("b") is not null, "其它标签状态不受影响");

        // Idle 不是终态：收到真实断线必须再重连一次（Stopped 才是终态）
        coordinator.Signal("b", new IOException("late"), DisconnectContext.Default, CancellationToken.None);
        await Harness.WaitUntilAsync(() => worker.Calls("b") == 2, "Idle 标签收到真实断线后重新重连一次");

        Harness.Pass("Isolation：多标签并发断线互不干扰 + Forget 只影响自身");
    }
}
