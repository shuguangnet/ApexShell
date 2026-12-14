// tests/MobileInteraction/SoftKeyboardChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class SoftKeyboardChecks
{
    internal static void Run()
    {
        HiddenKeyboardKeepsToolbar();
        VisibleKeyboardShrinksTerminal();
        TinyViewportCollapsesToolbar();
        InvalidInputIsSafe();
        Harness.Pass("SoftKeyboard: hidden / visible / collapse / invalid");
    }

    private static void HiddenKeyboardKeepsToolbar()
    {
        SoftKeyboardPlan plan = SoftKeyboardPolicy.Resolve(new SoftKeyboardLayout(800, 0, 44, 0));
        Harness.Check(!plan.KeyboardVisible, "无键盘");
        Harness.Equal(756.0, plan.TerminalHeight, "800 - 44");
        Harness.Check(!plan.ToolbarCollapsed, "工具栏保留");
        Harness.Check(!plan.ToolbarScrollable, "工具栏不滚动");
    }

    private static void VisibleKeyboardShrinksTerminal()
    {
        SoftKeyboardPlan plan = SoftKeyboardPolicy.Resolve(new SoftKeyboardLayout(800, 300, 44, 0));
        Harness.Check(plan.KeyboardVisible, "键盘可见");
        Harness.Equal(456.0, plan.TerminalHeight, "800 - 300 - 44");
        Harness.Check(!plan.ToolbarCollapsed, "456 高度下工具栏保留");
    }

    private static void TinyViewportCollapsesToolbar()
    {
        SoftKeyboardPlan plan = SoftKeyboardPolicy.Resolve(new SoftKeyboardLayout(800, 500, 44, 0));
        Harness.Check(plan.ToolbarCollapsed, "300 可用高度下收起工具栏");
        Harness.Equal(300.0, plan.TerminalHeight, "收起后把高度还给终端");
    }

    private static void InvalidInputIsSafe()
    {
        SoftKeyboardPlan zero = SoftKeyboardPolicy.Resolve(new SoftKeyboardLayout(0, 0, 0, 0));
        Harness.Equal(0.0, zero.TerminalHeight, "视口 0 → 高度 0");
        SoftKeyboardPlan tiny = SoftKeyboardPolicy.Resolve(new SoftKeyboardLayout(100, 50, 44, 0));
        Harness.Equal(50.0, tiny.TerminalHeight, "极小时不出现负高度");
        SoftKeyboardPlan nan = SoftKeyboardPolicy.Resolve(new SoftKeyboardLayout(double.NaN, double.NaN, double.NaN, double.NaN));
        Harness.Equal(0.0, nan.TerminalHeight, "NaN 不传播");
    }
}
