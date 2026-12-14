// tests/MobileTerminal/RecoveryChecks.cs（新增）
using System.Text;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class RecoveryChecks
{
    internal static async Task RunAsync()
    {
        await ReplayAfterViewLossAsync().ConfigureAwait(false);
        await DetachKeepsHistoryAsync().ConfigureAwait(false);
        await HiddenViewSkipsWriteAsync().ConfigureAwait(false);
        await ProbeDetectsDeadRendererAsync().ConfigureAwait(false);
        Harness.Pass("Recovery: stalled renderer, detach history, hidden skip, liveness probe");
    }

    private static async Task ReplayAfterViewLossAsync()
    {
        var slot = new TerminalViewSlot();
        var view = new FakeView("tab-1", generation: 1) { AutoAck = false };
        view.MarkReady();
        slot.Replace(view);

        int reasonCount = 0;
        TerminalRecoveryReason lastReason = default;
        var options = new TerminalOutputPumpOptions
        {
            RendererTimeout = TimeSpan.FromMilliseconds(60),
            ProbeTimeout = TimeSpan.FromMilliseconds(20),
            HistoryCapacityBytes = 64 * 1024,
        };
        var pump = new TerminalOutputPump(slot, options, (reason, token) =>
        {
            reasonCount++;
            lastReason = reason;
            return Task.CompletedTask;
        });

        byte[] payload = new byte[TerminalOutputWindow.ChunkBytes * 5];
        Array.Fill(payload, (byte)'a');
        await pump.WriteAsync(payload, CancellationToken.None).ConfigureAwait(false);

        Harness.Check(reasonCount >= 1, "5 块无 ACK 必须触发恢复回调");
        Harness.Equal(TerminalRecoveryReason.StalledRenderer, lastReason, "恢复原因必须是 StalledRenderer");
        Harness.Check(pump.Suspended, "恢复回调返回后必须保持暂停（只记历史，不阻塞会话）");
        Harness.Check(pump.History.Bytes >= TerminalOutputWindow.ChunkBytes * 5,
            "所有字节必须已进历史（含未 ACK 的）");
        pump.Close();
    }

    private static async Task DetachKeepsHistoryAsync()
    {
        var slot = new TerminalViewSlot();
        var options = new TerminalOutputPumpOptions { HistoryCapacityBytes = 64 * 1024 };
        var pump = new TerminalOutputPump(slot, options);

        await pump.WriteAsync(Encoding.UTF8.GetBytes("hello"), CancellationToken.None).ConfigureAwait(false);
        Harness.Check(pump.History.Bytes > 0, "没有视图时字节必须进历史");
        Harness.Equal(0, slot.Generation, "没有视图时 generation 保持 0");

        var rebuilt = new FakeView("tab-1", generation: 2);
        rebuilt.MarkReady();
        Harness.Equal(2, rebuilt.Generation, "重建视图 generation 必须递增");
        slot.Replace(rebuilt);
        await pump.ReplayAsync(pump.History.Snapshot(), CancellationToken.None).ConfigureAwait(false);

        Harness.Check(rebuilt.ResetSeen, "回放必须先 reset");
        Harness.Check(rebuilt.OutputText.Contains("hello"), "回放必须包含历史内容");
        Harness.Check(rebuilt.FitRequests >= 1, "回放结束必须请求 fit");
        pump.Close();
    }

    private static async Task HiddenViewSkipsWriteAsync()
    {
        var slot = new TerminalViewSlot();
        var pump = new TerminalOutputPump(slot, new TerminalOutputPumpOptions { HistoryCapacityBytes = 64 * 1024 });
        var view = new FakeView { IsVisible = false };
        view.MarkReady();
        slot.Replace(view);

        await pump.WriteAsync(Encoding.UTF8.GetBytes("hidden-output"), CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(0, view.Writes.Count, "不可见时不得推流");
        Harness.Check(pump.History.Bytes > 0, "不可见时必须记历史");

        view.IsVisible = true;
        await pump.ReplayAsync(pump.History.Snapshot(), CancellationToken.None).ConfigureAwait(false);
        Harness.Check(view.OutputText.Contains("hidden-output"), "恢复可见后必须用历史追赶");
        pump.Close();
    }

    private static async Task ProbeDetectsDeadRendererAsync()
    {
        var slot = new TerminalViewSlot();
        var pump = new TerminalOutputPump(slot, new TerminalOutputPumpOptions
        {
            ProbeTimeout = TimeSpan.FromMilliseconds(120),
            HistoryCapacityBytes = 64 * 1024,
        });
        var view = new FakeView();
        view.MarkReady();
        slot.Replace(view);
        view.Attach(new PumpBridge(pump));

        Harness.Check(await pump.ProbeAsync(CancellationToken.None).ConfigureAwait(false),
            "页面存活（回 ACK）时探测必须成功");

        view.AutoAck = false;
        Harness.Check(!await pump.ProbeAsync(CancellationToken.None).ConfigureAwait(false),
            "页面不回应时探测必须失败（判定死亡）");
        pump.Close();
    }
}

/// <summary>只实现 <c>outputAck</c> 的桥（探测需要它把 ACK 送回泵）。</summary>
internal sealed class PumpBridge(TerminalOutputPump pump) : ITerminalBridge
{
    public void OnReady(ITerminalView view) { }
    public void OnResize(ITerminalView view, TerminalSize size) { }
    public void OnInput(ITerminalView view, string text) { }
    public void OnInputTooLong(ITerminalView view) { }
    public void OnControl(ITerminalView view, char control) { }
    public void OnCommand(ITerminalView view) { }
    public void OnHistory(ITerminalView view) { }
    public void OnCopy(ITerminalView view, string? selection) { }
    public void OnShortcut(ITerminalView view, string action) { }
    public void OnDraftPaste(ITerminalView view) { }
    public void OnMenu(ITerminalView view, bool hasSelection) { }
    public void OnPaste(ITerminalView view) { }
    public void OnWorkingDirectory(ITerminalView view, string path) { }
    public void OnPromptPath(ITerminalView view, string user, string path) { }
    public void OnOutputAck(ITerminalView view, long sequence) => pump.Acknowledge(sequence);
}
