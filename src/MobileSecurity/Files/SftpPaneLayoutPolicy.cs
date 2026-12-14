namespace ApexShell.Mobile.Security;

/// <summary>
/// 「终端 / 文件」两种布局的纯决策。
/// <para>
/// 与 T6 的标签栏共存的三种形态（全部可在 <c>net10.0</c> 单测里断言，不依赖 MAUI 尺寸事件）：
/// <list type="bullet">
/// <item><b>手机竖屏</b>：单屏切换。<see cref="SftpViewMode.Terminal"/> 时文件面板不占布局，
///       切到 <see cref="SftpViewMode.Files"/> 时终端 WebView 仍在（不销毁，避免 T5 重连），
///       只是被遮挡/折叠——这是移动端与桌面的关键差异：桌面可以同时看两栏。</item>
/// <item><b>平板/横屏</b>（宽度 ≥ <see cref="SplitBreakpointDp"/>）：分栏，终端在上、文件在下，
///       与桌面 <c>SessionPane</c> 的上下分栏（<c>SessionPane.xaml</c> 的 <c>FilePaneRow</c>）同构。</item>
/// <item><b>软键盘弹出 / 高度不足</b>：强制回到单屏终端视图（T6 的 <c>SoftKeyboardPolicy</c> 会给出高度）。</item>
/// </list>
/// </para>
/// </summary>
public static class SftpPaneLayoutPolicy
{
    /// <summary>分栏阈值（dp）：低于它是手机，以上是平板/横屏。<c>SessionPane.PaneSizeChanged</c> 用 505 px 收起导航栏，口径相近。</summary>
    public const double SplitBreakpointDp = 720;

    /// <summary>文件面板最小高度（dp），来自桌面 <c>FilePaneRow.MinHeight = 147</c>（<c>SessionPane.Files.cs:78</c>）。</summary>
    public const double MinFilesHeightDp = 147;

    /// <summary>键盘弹出时至少保留的终端高度（dp）。</summary>
    public const double MinTerminalHeightDp = 120;

    public static SftpPaneLayout Decide(double widthDp, bool keyboardVisible)
    {
        if (widthDp <= 0) return SftpPaneLayout.Single;
        if (keyboardVisible) return SftpPaneLayout.Single;
        return widthDp >= SplitBreakpointDp ? SftpPaneLayout.Split : SftpPaneLayout.Single;
    }

    /// <summary>
    /// 单屏模式下"当前应该显示哪个视图"。
    /// 关掉文件开关（用户收起面板）时永远回到终端；键盘弹出时也回到终端（否则输入没地方显示）。
    /// </summary>
    public static SftpViewMode Visible(SftpPaneLayout layout, SftpViewMode requested, bool panelOpen, bool keyboardVisible)
    {
        if (layout == SftpPaneLayout.Split) return requested;   // 分栏时两栏都在，requested 只决定焦点
        if (!panelOpen || keyboardVisible) return SftpViewMode.Terminal;
        return requested;
    }

    /// <summary>
    /// 分栏时文件面板的高度：尽量给 <paramref name="availableHeightDp"/> 的 56%（桌面
    /// <c>SessionPane.Files.cs:60</c> 的 <c>.56</c>），并夹在最小高度与"留够终端"之间。
    /// </summary>
    public static double FilesHeight(double availableHeightDp, double requestedHeightDp = 0)
    {
        if (availableHeightDp <= 0) return MinFilesHeightDp;

        double preferred = requestedHeightDp > 0 ? requestedHeightDp : availableHeightDp * .56;
        double max = Math.Max(MinFilesHeightDp, availableHeightDp - MinTerminalHeightDp);
        return Math.Clamp(preferred, MinFilesHeightDp, max);
    }
}
