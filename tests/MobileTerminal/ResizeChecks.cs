// tests/MobileTerminal/ResizeChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class ResizeChecks
{
    internal static async Task RunAsync()
    {
        await RejectsZeroAndClampsAsync().ConfigureAwait(false);
        await DebouncesBurst().ConfigureAwait(false);
        await NoChangeReturnsNull().ConfigureAwait(false);
        Harness.Pass("Resize: reject <2, clamp >1000/10000, 150ms debounce keeps last value, no-op when unchanged");
    }

    private static Task RejectsZeroAndClampsAsync()
    {
        var coordinator = new TerminalResizeCoordinator(TimeSpan.Zero, static (_, _) => Task.CompletedTask);
        Harness.Check(!coordinator.Offer(0, 0, 0, 0, out _), "0x0 必须被拒绝");
        Harness.Equal(1, coordinator.Rejected, "拒绝计数");
        Harness.Check(!coordinator.Offer(1, 24, 0, 0, out _), "1 列必须被拒绝");
        Harness.Check(coordinator.Offer(2, 2, 0, 0, out TerminalSize minimum), "2x2 是最小合法值");
        Harness.Equal(2u, minimum.Columns, "2 列");
        Harness.Check(coordinator.Offer(5000, 5000, 99999, 99999, out TerminalSize clamped), "超大值必须夹取而不是拒绝");
        Harness.Equal(TerminalSizeGuard.MaxColumns, clamped.Columns, "列夹到 1000");
        Harness.Equal(TerminalSizeGuard.MaxRows, clamped.Rows, "行夹到 1000");
        Harness.Equal(TerminalSizeGuard.MaxPixels, clamped.Width, "宽度夹到 10000");
        Harness.Equal(TerminalSizeGuard.MaxPixels, clamped.Height, "高度夹到 10000");
        return Task.CompletedTask;
    }

    private static async Task DebouncesBurst()
    {
        using var gate = new SemaphoreSlim(0);
        var coordinator = new TerminalResizeCoordinator(
            TimeSpan.FromMilliseconds(150), (_, _) => gate.WaitAsync());
        Harness.Check(coordinator.Offer(80, 24, 0, 0, out _), "第一次上报合法");
        Task<TerminalSize?> settle = coordinator.SettleAsync(TerminalSize.Default, CancellationToken.None);
        Harness.Check(coordinator.Offer(90, 30, 0, 0, out _), "第二次上报合法");
        Harness.Check(coordinator.Offer(100, 40, 0, 0, out _), "第三次上报合法");

        gate.Release(3);   // 放行所有静默期等待（注入的 delay 不睡眠）
        TerminalSize? accepted = await settle.ConfigureAwait(false);
        Harness.Check(accepted is not null, "必须返回一个待应用尺寸");
        Harness.Equal(100u, accepted!.Value.Columns, "必须只应用最后一次（100 列）");
        Harness.Equal(40u, accepted.Value.Rows, "必须只应用最后一次（40 行）");
        Harness.Equal(3, coordinator.Offers, "三次上报全部计数");
    }

    private static async Task NoChangeReturnsNull()
    {
        var coordinator = new TerminalResizeCoordinator(TimeSpan.Zero, static (_, _) => Task.CompletedTask);
        Harness.Check(coordinator.Offer(80, 24, 0, 0, out TerminalSize size), "上报合法");
        var applied = new TerminalSize(80, 24, 0, 0);
        TerminalSize? next = await coordinator.SettleAsync(applied, CancellationToken.None).ConfigureAwait(false);
        Harness.Check(next is null, "与已应用值相同必须返回 null（避免重复 SIGWINCH）");
        Harness.Equal(size, coordinator.Latest, "Latest 必须是最新合法值");
    }
}
