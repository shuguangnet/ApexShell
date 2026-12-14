namespace ApexShell.Mobile.Security;

/// <summary>标签内三段：终端 / 文件 / 监控（T6 提供终端，T8 提供文件，T9 提供监控）。</summary>
public enum MonitorSection
{
    Terminal,
    Files,
    Monitor
}

/// <summary>手机单屏 / 平板侧栏。</summary>
public enum MonitorPaneLayout
{
    Single,
    Split
}

/// <summary>
/// 监控面板在标签内的布局决策（纯函数，可在 net10.0 单测里断言）。
/// <para>
/// 与 T8 的 <c>SftpPaneLayoutPolicy</c>（T8 文档行 <c>1259</c>）刻意保持同一组常量与语义，
/// 这样"终端 / 文件 / 监控"三段在手机与平板上不会出现两种断点。
/// </para>
/// </summary>
public static class MonitorLayoutPolicy
{
    /// <summary>与 T8 <c>SftpPaneLayoutPolicy.SplitBreakpointDp</c> 相同的分栏阈值。</summary>
    public const double SplitBreakpointDp = 720;

    public const double MinSidebarWidthDp = 280;
    public const double MaxSidebarWidthDp = 420;
    public const double MinContentWidthDp = 320;

    public static MonitorPaneLayout Decide(double widthDp, bool keyboardVisible)
    {
        if (!double.IsFinite(widthDp) || widthDp <= 0) return MonitorPaneLayout.Single;
        if (keyboardVisible) return MonitorPaneLayout.Single;   // 键盘弹出时侧栏挡住输入
        return widthDp >= SplitBreakpointDp ? MonitorPaneLayout.Split : MonitorPaneLayout.Single;
    }

    /// <summary>平板侧栏宽度：默认 38% 可用宽度，夹在 280..min(420, 可用宽度 − 320)。</summary>
    public static double SidebarWidth(double availableWidthDp, double requestedWidthDp = 0)
    {
        if (!double.IsFinite(availableWidthDp) || availableWidthDp <= 0) return MinSidebarWidthDp;

        double preferred = requestedWidthDp > 0 ? requestedWidthDp : availableWidthDp * .38;
        double max = Math.Max(MinSidebarWidthDp, Math.Min(MaxSidebarWidthDp, availableWidthDp - MinContentWidthDp));
        return Math.Clamp(preferred, MinSidebarWidthDp, max);
    }

    /// <summary>
    /// 监控视图是否应该占据内容区。
    /// 分栏：只看用户是否展开监控（<paramref name="monitorOpen"/>）；
    /// 单屏：必须同时选中"监控"分段，否则仍然显示终端/文件。
    /// </summary>
    public static bool ShowMonitor(MonitorPaneLayout layout, MonitorSection requested, bool monitorOpen)
    {
        if (!monitorOpen) return false;
        return layout == MonitorPaneLayout.Split || requested == MonitorSection.Monitor;
    }
}
