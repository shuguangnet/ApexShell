// tests/MobileInteraction/ModifierLockChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class ModifierLockChecks
{
    internal static void Run()
    {
        SingleTapArmsOnce();
        DoubleTapLocks();
        SlowSecondTapCancels();
        LockedTapReleases();
        ConsumeOnlyClearsOnce();
        AutoResetExpires();
        CtrlAndAltAreIndependent();
        ResetClearsEverything();
        Harness.Pass("ModifierLock: once / double-tap lock / slow cancel / consume / auto reset / independent / reset");
    }

    private static void SingleTapArmsOnce()
    {
        var state = new ModifierLockState();
        Harness.Equal(ModifierLockMode.Once, state.Tap(TerminalModifier.Ctrl, 0), "单按 → Once");
        Harness.Equal(new ModifierCombo(true, false), state.Combo, "Combo 报告 Ctrl");
        Harness.Check(state.Consume(), "Consume 报告发生了变化");
        Harness.Equal(ModifierLockMode.Off, state.Ctrl, "发送后 Once 复位");
    }

    private static void DoubleTapLocks()
    {
        var state = new ModifierLockState();
        state.Tap(TerminalModifier.Ctrl, 1000);
        Harness.Equal(ModifierLockMode.Locked, state.Tap(TerminalModifier.Ctrl, 1400), "420ms 内再点 → Locked");
        Harness.Check(!state.Consume(), "Locked 不被 Consume 复位");
        Harness.Equal(ModifierLockMode.Locked, state.Ctrl, "Consume 后仍锁定");
    }

    private static void SlowSecondTapCancels()
    {
        var state = new ModifierLockState();
        state.Tap(TerminalModifier.Ctrl, 0);
        Harness.Equal(ModifierLockMode.Off, state.Tap(TerminalModifier.Ctrl, 421), "超窗口再点 → Off");
    }

    private static void LockedTapReleases()
    {
        var state = new ModifierLockState();
        state.Tap(TerminalModifier.Ctrl, 0);
        state.Tap(TerminalModifier.Ctrl, 100);
        Harness.Equal(ModifierLockMode.Off, state.Tap(TerminalModifier.Ctrl, 5000), "锁定后再点 → Off");
    }

    private static void ConsumeOnlyClearsOnce()
    {
        var state = new ModifierLockState();
        state.Tap(TerminalModifier.Alt, 0);
        state.Tap(TerminalModifier.Alt, 10);       // Locked
        state.Tap(TerminalModifier.Ctrl, 20);      // Once
        state.Consume();
        Harness.Equal(ModifierLockMode.Locked, state.Alt, "Alt 的 Locked 保留");
        Harness.Equal(ModifierLockMode.Off, state.Ctrl, "Ctrl 的 Once 清除");
    }

    private static void AutoResetExpires()
    {
        var state = new ModifierLockState();
        state.Tap(TerminalModifier.Ctrl, 0);
        Harness.Check(!state.Tick(7999), "8s 内不复位");
        Harness.Check(state.Tick(8000), "到 8s 自动复位");
        Harness.Equal(ModifierLockMode.Off, state.Ctrl, "复位后是 Off");
    }

    private static void CtrlAndAltAreIndependent()
    {
        var state = new ModifierLockState();
        state.Tap(TerminalModifier.Ctrl, 0);
        state.Tap(TerminalModifier.Alt, 50);
        Harness.Equal(new ModifierCombo(true, true), state.Combo, "Ctrl+Alt 同时生效");
        Harness.Equal("Ctrl+Alt", state.Combo.ToString(), "组合的字符串");
    }

    private static void ResetClearsEverything()
    {
        var state = new ModifierLockState();
        state.Tap(TerminalModifier.Ctrl, 0);
        state.Tap(TerminalModifier.Ctrl, 10);
        state.Tap(TerminalModifier.Alt, 20);
        state.Reset();
        Harness.Equal(ModifierCombo.None, state.Combo, "Reset 清空");
        Harness.Equal(ModifierLockMode.Once, state.Tap(TerminalModifier.Ctrl, 30), "Reset 后重新计数（不会误判双击）");
    }
}
