// tests/MobileTerminal/ConcurrencyChecks.cs（新增）
using System.Text;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class ConcurrencyChecks
{
    internal static async Task RunAsync()
    {
        await ReplayDoesNotInterleaveLiveOutputAsync().ConfigureAwait(false);
        await PulseResizeEmitsTwoDistinctFramesAsync().ConfigureAwait(false);
        Harness.Pass("Concurrency: replay blocks live output (no interleave/duplicate), pulse emits rows-1 then rows");
    }

    private static async Task ReplayDoesNotInterleaveLiveOutputAsync()
    {
        var slot = new TerminalViewSlot();
        var view = new FakeView();
        view.MarkReady();
        slot.Replace(view);
        var pump = new TerminalOutputPump(slot, new TerminalOutputPumpOptions { HistoryCapacityBytes = 64 * 1024 });
        view.Attach(new PumpBridge(pump));

        pump.Suspend();
        await pump.WriteAsync(Encoding.UTF8.GetBytes("old"), CancellationToken.None).ConfigureAwait(false);
        pump.Resume();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.WriteGate = gate;
        Task replay = pump.ReplayAsync(pump.History.Snapshot(), CancellationToken.None);
        await Task.Delay(30).ConfigureAwait(false);
        Task live = pump.WriteAsync(Encoding.UTF8.GetBytes("new"), CancellationToken.None);
        await Task.Delay(30).ConfigureAwait(false);

        Harness.Check(!view.OutputText.Contains("new"),
            "回放期间实时数据不得写入视图（必须阻塞在 outputGate，而不是插队）");
        gate.TrySetResult();
        await replay.ConfigureAwait(false);
        await live.ConfigureAwait(false);

        string text = view.OutputText;
        Harness.Equal(1, Occurrences(text, "old"), "历史只回放一次");
        Harness.Equal(1, Occurrences(text, "new"), "实时数据只写一次（不重复）");
        Harness.Check(text.LastIndexOf("new", StringComparison.Ordinal) >
                      text.LastIndexOf("old", StringComparison.Ordinal),
            "实时数据必须整体排在回放之后（不乱序）");
        pump.Close();
    }

    private static async Task PulseResizeEmitsTwoDistinctFramesAsync()
    {
        var slot = new TerminalViewSlot();
        var view = new FakeView();
        view.MarkReady();
        slot.Replace(view);
        var factory = new FakeFactory();
        var controller = new TerminalSessionController(
            factory, slot, static (_, _, _) => HostKeyDecision.Save);
        controller.OnResize(view, new TerminalSize(80, 30, 0, 0));
        await controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);
        await controller.Pump.WriteAsync(Encoding.UTF8.GetBytes("\u001b[?1049h"), CancellationToken.None)
            .ConfigureAwait(false);

        var rebuilt = new FakeView("tab-1", generation: 2);
        rebuilt.MarkReady();
        await controller.RebuildAsync(rebuilt, CancellationToken.None).ConfigureAwait(false);

        IReadOnlyList<TerminalSize> sizes = factory.Channel.Sizes;
        List<TerminalSize> list = sizes.ToList();
        int shrunk = list.FindIndex(size => size.Rows == 29);
        int restored = list.FindIndex(size => size.Rows == 30);
        Harness.Check(shrunk >= 0, "脉冲必须先发 rows-1（否则 TerminalInputQueue 只看到同尺寸，无 SIGWINCH）");
        Harness.Check(restored >= 0, "脉冲必须再发 rows");
        Harness.Check(shrunk < restored, "rows-1 必须早于 rows");
        Harness.Equal(1, list.Count(size => size.Rows == 29), "只脉冲一次");
        await controller.DisposeAsync().ConfigureAwait(false);
    }

    private static int Occurrences(string text, string needle)
    {
        int count = 0, index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
