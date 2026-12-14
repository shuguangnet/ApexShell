// tests/MobileTerminal/SessionChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class SessionChecks
{
    internal static async Task RunAsync()
    {
        await RejectsDesktopOnlyAsync().ConfigureAwait(false);
        await FailureSetsFailedAsync().ConfigureAwait(false);
        await ConnectUsesLatestResizeAsync().ConfigureAwait(false);
        await InputAndControlRouteAsync().ConfigureAwait(false);
        await InputRejectionAsync().ConfigureAwait(false);
        await ReadCompletionAsync().ConfigureAwait(false);
        await AckAndSecretAsync().ConfigureAwait(false);
        await DisconnectDisposesAsync().ConfigureAwait(false);
        Harness.Pass("Session: desktop-only gate, failure, initial size, input/control, rejection, read completion, ack, secret, disconnect");
    }

    private sealed record Context(
        TerminalSessionController Controller,
        FakeFactory Factory,
        FakeView View,
        FakeUi Ui,
        FakeCredentials Credentials,
        TerminalViewSlot Slot);

    private static Context Create(TerminalOutputPumpOptions? options = null)
    {
        var slot = new TerminalViewSlot();
        var view = new FakeView();
        view.MarkReady();
        slot.Replace(view);
        var factory = new FakeFactory();
        var ui = new FakeUi();
        var credentials = new FakeCredentials();
        var controller = new TerminalSessionController(
            factory,
            slot,
            (identity, previous, token) => HostKeyDecision.Save,
            credentials,
            ui,
            translate: null,
            options: options);
        return new Context(controller, factory, view, ui, credentials, slot);
    }

    private static async Task RejectsDesktopOnlyAsync()
    {
        Context context = Create();
        await context.Controller.ConnectAsync(Fixture.Request(Fixture.RdpServer()), CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Equal(TerminalSessionState.Failed, context.Controller.State, "RDP 必须失败（桌面专属）");
        Harness.Equal(0, context.Factory.Calls, "桌面专属连接不得调用 factory");
        Harness.Check(context.View.Statuses.Count > 0, "必须下发原因提示");
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task FailureSetsFailedAsync()
    {
        Context context = Create();
        context.Factory.Failure = new IOException("boom");
        await context.Controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Equal(TerminalSessionState.Failed, context.Controller.State, "factory 抛异常必须进入 Failed");
        Harness.Equal(1, context.Factory.Calls, "只尝试一次（重连由 T6 决定）");
        Harness.Check(context.View.Notices.Any(note => note.Contains("boom")), "必须把原因显示给用户");
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task ConnectUsesLatestResizeAsync()
    {
        Context context = Create();
        context.Controller.OnResize(context.View, new TerminalSize(120, 40, 2400, 800));
        await context.Controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Equal(TerminalSessionState.Connected, context.Controller.State, "必须连接成功");
        Harness.Equal(120u, context.Factory.LastSize.Columns, "初始 PTY 列数必须取最新上报");
        Harness.Equal(40u, context.Factory.LastSize.Rows, "初始 PTY 行数必须取最新上报");
        Harness.Equal(120u, context.Controller.Size.Columns, "控制器记录的已应用尺寸");
        Harness.Check(context.View.ResetSeen, "连接后必须 reset 页面");
        Harness.Check(context.View.Lines.Any(line => line.Contains("连接主机成功")), "必须显示连接成功行");
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task InputAndControlRouteAsync()
    {
        Context context = Create();
        await context.Controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);

        context.Controller.OnInput(context.View, "ls\r");
        Harness.Check(context.Factory.Channel.Sent.Contains("ls\r"), "普通输入必须进 TrySend");

        context.Controller.OnControl(context.View, '\u0003');
        await Harness.WaitUntilAsync(
            () => context.View.ControlWritten.Contains('\u0003'), "controlWritten 必须下发").ConfigureAwait(false);
        Harness.Check(context.Factory.Channel.Sent.Contains("\u0003"), "Ctrl+C 必须走 SendControlAsync");

        context.Controller.OnInput(context.View, "\u0004");
        await Harness.WaitUntilAsync(
            () => context.Factory.Channel.Sent.Contains("\u0004"), "Ctrl+D 必须走 SendControlAsync").ConfigureAwait(false);
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task InputRejectionAsync()
    {
        Context context = Create();
        await context.Controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);
        context.Factory.Channel.RejectInput = true;
        context.Controller.OnInput(context.View, "too-much");
        Harness.Check(context.Ui.Calls.Contains("rejected"), "队列满必须交给 T6 提示");
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task ReadCompletionAsync()
    {
        Context context = Create();
        await context.Controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);
        context.Factory.Channel.Complete();
        await Harness.WaitUntilAsync(
            () => context.Controller.State == TerminalSessionState.Disconnected,
            "ReadAsync 结束后必须进入 Disconnected").ConfigureAwait(false);
        Harness.Check(context.View.Notices.Any(note => note.Contains("SSH 会话已结束")),
            "必须提示会话结束");
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task AckAndSecretAsync()
    {
        Context context = Create();
        await context.Controller.ConnectAsync(
            Fixture.Request(Fixture.Server(), remember: true), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, context.Credentials.Count, "RememberSecret 必须保存一次");
        Harness.Equal(0, context.Controller.Pump.Window.PendingBytes,
            "回放块必须被 ACK 清空（FakeView 自动 ACK）");
        context.Controller.OnOutputAck(context.View, long.MaxValue);   // 异代/未来序号
        Harness.Equal(0, context.Controller.Pump.Window.PendingBytes, "非法 ACK 不得改变窗口");
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task DisconnectDisposesAsync()
    {
        Context context = Create();
        await context.Controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);
        await context.Controller.DisconnectAsync().ConfigureAwait(false);
        Harness.Check(context.Factory.Channel.Disposed, "断开必须 Dispose 通道");
        Harness.Equal(TerminalSessionState.Disconnected, context.Controller.State, "状态必须是 Disconnected");
        await context.Controller.DisposeAsync().ConfigureAwait(false);
    }
}
