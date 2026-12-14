// tests/MobileTerminal/HostKeyChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class HostKeyChecks
{
    internal static void Run()
    {
        PassesPreviousFingerprint();
        ReturnsDecisionVerbatim();
        CancelTokenShortCircuits();
        CancelAfterConfirmBecomesCancel();
        NeverTouchesDisk();
        Harness.Pass("HostKey: passthrough previous, verbatim decision, token cancel, no disk I/O");
    }

    private static void PassesPreviousFingerprint()
    {
        var prompt = new FakePrompt { Decision = HostKeyDecision.Save };
        var policy = new MobileHostKeyPolicy(prompt);
        HostIdentity identity = Fixture.Host("SHA256:new");
        Harness.Equal(HostKeyDecision.Save,
            policy.Decide(identity, "SHA256:old", CancellationToken.None), "原样返回 Save");
        Harness.Equal(1, prompt.Calls, "必须询问一次");
        Harness.Equal("SHA256:old", prompt.Previous, "必须把磁盘上的旧指纹透传给 UI");
    }

    private static void ReturnsDecisionVerbatim()
    {
        foreach (HostKeyDecision decision in new[]
                 { HostKeyDecision.Once, HostKeyDecision.Save, HostKeyDecision.Cancel })
        {
            var prompt = new FakePrompt { Decision = decision };
            var policy = new MobileHostKeyPolicy(prompt);
            Harness.Equal(decision, policy.Decide(Fixture.Host("SHA256:x"), null, CancellationToken.None),
                "决策必须原样返回：" + decision);
        }
    }

    private static void CancelTokenShortCircuits()
    {
        var prompt = new FakePrompt();
        var policy = new MobileHostKeyPolicy(prompt);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Harness.Equal(HostKeyDecision.Cancel, policy.Decide(Fixture.Host(), null, cts.Token),
            "已取消必须直接 Cancel");
        Harness.Equal(0, prompt.Calls, "已取消不得弹窗");
    }

    private static void CancelAfterConfirmBecomesCancel()
    {
        using var cts = new CancellationTokenSource();
        var prompt = new FakePrompt { Decision = HostKeyDecision.Save, CancelOnConfirm = cts };
        var policy = new MobileHostKeyPolicy(prompt);
        Harness.Equal(HostKeyDecision.Cancel, policy.Decide(Fixture.Host(), null, cts.Token),
            "确认期间取消必须降级为 Cancel（防止页面关闭后仍信任）");
    }

    private static void NeverTouchesDisk()
    {
        string directory = Harness.Temp("hostkey");
        try
        {
            var pins = new HostPins(directory);          // 只读构造：不创建文件
            var prompt = new FakePrompt { Decision = HostKeyDecision.Save };
            var policy = new MobileHostKeyPolicy(prompt);
            policy.Decide(Fixture.Host("SHA256:x"), null, CancellationToken.None);
            Harness.Check(!File.Exists(Path.Combine(directory, "host-keys.json")),
                "策略不得写盘：落盘由 Core 的 VerifyInteractive 负责（阻断项 2）");
            Harness.Equal(null, pins.Get("example.com", 22), "pin 仍为空");
        }
        finally { Harness.Cleanup(directory); }
    }
}

internal static class KeyEncoderChecks
{
    internal static void Run()
    {
        NormalAndApplicationCursor();
        FunctionKeys();
        ControlLetters();
        EditingKeys();
        Harness.Pass("KeyEncoder: CSI/SS3 cursor, F1-F12, Ctrl+A..Z, editing keys");
    }

    private static void NormalAndApplicationCursor()
    {
        var encoder = new TerminalKeyEncoder();
        Harness.Equal("\u001b[A", encoder.ArrowUp, "普通模式方向键是 CSI");
        Harness.Equal("\u001b[H", encoder.Home, "普通模式 Home 是 CSI");
        encoder.ApplicationCursorKeys = true;
        Harness.Equal("\u001bOA", encoder.ArrowUp, "应用模式方向键是 SS3");
        Harness.Equal("\u001bOD", encoder.ArrowLeft, "应用模式左键是 SS3");
        Harness.Equal("\u001bOF", encoder.End, "应用模式 End 是 SS3");
    }

    private static void FunctionKeys()
    {
        var encoder = new TerminalKeyEncoder();
        Harness.Equal("\u001bOP", encoder.Function(1), "F1 是 SS3 P");
        Harness.Equal("\u001bOS", encoder.Function(4), "F4 是 SS3 S");
        Harness.Equal("\u001b[15~", encoder.Function(5), "F5 是 CSI 15~");
        Harness.Equal("\u001b[24~", encoder.Function(12), "F12 是 CSI 24~");
        Harness.Throws<ArgumentOutOfRangeException>(() => encoder.Function(13), "F13 必须拒绝");
    }

    private static void ControlLetters()
    {
        var encoder = new TerminalKeyEncoder();
        Harness.Equal("\u0001", encoder.Control('a'), "Ctrl+A");
        Harness.Equal("\u0003", encoder.Control('C'), "Ctrl+C");
        Harness.Equal("\u001a", encoder.Control('z'), "Ctrl+Z");
        Harness.Throws<ArgumentOutOfRangeException>(() => encoder.Control('1'), "Ctrl+1 必须拒绝");
        Harness.Equal("\u001bx", encoder.Alt('x'), "Alt 是 ESC 前缀");
    }

    private static void EditingKeys()
    {
        var encoder = new TerminalKeyEncoder();
        Harness.Equal("\u001b[Z", encoder.BackTab, "Shift+Tab 是 CBT");
        Harness.Equal("\u001b[3~", encoder.Delete, "Delete");
        Harness.Equal("\u001b[5~", encoder.PageUp, "PageUp");
        Harness.Equal("\u001b[6~", encoder.PageDown, "PageDown");
        Harness.Equal("\r", encoder.Enter, "Enter 是 CR（PTY 的 ICRNL 会转 LF）");
        Harness.Equal("\u007f", encoder.Backspace, "Backspace 是 DEL");
    }
}
