// src/MobileSecurity/Interaction/SoftKeyboardPolicy.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>一次键盘/布局测量的输入（全部是设备无关单位，MAUI 用 DIP）。</summary>
public readonly record struct SoftKeyboardLayout(
    double ViewportHeight,
    double KeyboardHeight,
    double ToolbarHeight,
    double SafeAreaBottom);

/// <summary>布局决策的输出。</summary>
public readonly record struct SoftKeyboardPlan(
    bool KeyboardVisible,
    double TerminalHeight,
    bool ToolbarCollapsed,
    bool ToolbarScrollable)
{
    /// <summary>是否需要通知页面重新 fit（T5 <c>ITerminalView.RequestFitAsync</c>）。</summary>
    public bool RequiresFit { get; init; }
}

/// <summary>
/// 软键盘与快捷键栏的高度分配。纯计算，无 MAUI 依赖，可精确单测。
/// <para>
/// 规则：
/// <list type="number">
/// <item>终端高度 = 视口 − 键盘 − 安全区 − 工具栏；</item>
/// <item>终端高度 &lt; <see cref="CollapseThreshold"/> 时**收起工具栏**（打字优先），把高度还给终端；</item>
/// <item>终端高度 &lt; <see cref="ScrollThreshold"/> 时工具栏改为单行横向滚动（保住方向键/Esc）；</item>
/// <item>终端高度永远不低于 <see cref="MinTerminalHeight"/>（低于此值 xterm 的 FitAddon 会算出 &lt; 2 行，被 T5 的
///       <c>TerminalSizeGuard</c> 拒绝，等于白算一次尺寸）。</item>
/// </list>
/// </para>
/// </summary>
public static class SoftKeyboardPolicy
{
    /// <summary>终端最小高度（约 3 行 14px 等宽 + 内边距）。</summary>
    public const double MinTerminalHeight = 96;

    /// <summary>低于此高度收起工具栏（约 5 行）。</summary>
    public const double CollapseThreshold = 320;

    /// <summary>低于此高度工具栏退化为单行滚动（约 4 行）。</summary>
    public const double ScrollThreshold = 220;

    public static SoftKeyboardPlan Resolve(SoftKeyboardLayout layout)
    {
        if (!double.IsFinite(layout.ViewportHeight) || layout.ViewportHeight <= 0)
            return new(false, 0, false, false);

        double keyboard = double.IsFinite(layout.KeyboardHeight) ? Math.Max(0, layout.KeyboardHeight) : 0;
        double safeArea = double.IsFinite(layout.SafeAreaBottom) ? Math.Max(0, layout.SafeAreaBottom) : 0;
        double toolbar = double.IsFinite(layout.ToolbarHeight) ? Math.Max(0, layout.ToolbarHeight) : 0;

        double available = Math.Max(0, layout.ViewportHeight - keyboard - safeArea);
        bool keyboardVisible = keyboard > 1;      // 1 DIP 以内视为噪声（部分机型收起时仍有 0.5）
        double terminal = available - toolbar;
        bool collapsed = toolbar > 0 && terminal < CollapseThreshold;
        if (collapsed) terminal = available;
        bool scrollable = toolbar > 0 && !collapsed && terminal < ScrollThreshold;
        double floor = Math.Min(MinTerminalHeight, available);
        terminal = Math.Clamp(terminal, floor, Math.Max(floor, available));
        return new SoftKeyboardPlan(keyboardVisible, terminal, collapsed, scrollable) { RequiresFit = true };
    }
}
