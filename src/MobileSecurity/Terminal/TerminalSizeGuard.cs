// src/MobileSecurity/Terminal/TerminalSizeGuard.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 终端行列/像素的合法区间。<see cref="TryClamp"/> 与桌面
/// <c>SessionPane.xaml.cs:491-496</c> 的 <c>Number(...)</c> 完全同口径：
/// cols/rows 必在 2..1000，width/height 夹到 0..10000。
/// <para>
/// 关键规则：cols/rows &lt; 2 时**拒绝**（不是夹到 2）。xterm 的 <c>FitAddon</c> 在极小视口
/// 会算出 1 列/1 行，若把它发给 PTY，<c>SIGWINCH</c> 会让 vim/top 反复重排；桌面是"小于即丢弃"，
/// 移动端必须一致，否则键盘弹出瞬间会产生一次 1×1 的 PTY 抖动。
/// </para>
/// </summary>
public static class TerminalSizeGuard
{
    public const uint MinColumns = 2;
    public const uint MaxColumns = 1000;
    public const uint MinRows = 2;
    public const uint MaxRows = 1000;
    public const uint MaxPixels = 10000;

    /// <summary>校验并夹取。col/row 低于下限返回 false（调用方应丢弃本次上报）。</summary>
    public static bool TryClamp(uint columns, uint rows, uint width, uint height, out TerminalSize size)
    {
        size = TerminalSize.Default;
        if (columns < MinColumns || rows < MinRows) return false;
        size = new TerminalSize(
            Math.Clamp(columns, MinColumns, MaxColumns),
            Math.Clamp(rows, MinRows, MaxRows),
            Math.Min(width, MaxPixels),
            Math.Min(height, MaxPixels));
        return true;
    }

    /// <summary>
    /// 从 JSON 数字（可能是负数、可能是 0）构造。负数/超 int 范围一律拒绝，
    /// 避免 <c>(uint)negative</c> 的静默回绕（C# 的 unchecked 转换会把 -1 变成 4294967295）。
    /// </summary>
    public static bool TryFromJson(long columns, long rows, long width, long height, out TerminalSize size)
    {
        size = TerminalSize.Default;
        if (columns < 0 || rows < 0 || width < 0 || height < 0) return false;
        if (columns > uint.MaxValue || rows > uint.MaxValue ||
            width > uint.MaxValue || height > uint.MaxValue) return false;
        return TryClamp((uint)columns, (uint)rows, (uint)width, (uint)height, out size);
    }
}
