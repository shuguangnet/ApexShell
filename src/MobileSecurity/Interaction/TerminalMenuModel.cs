// src/MobileSecurity/Interaction/TerminalMenuModel.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>长按菜单的动作。与桌面 <c>BuildTerminalMenu</c> 的 11 项一一对应（去掉"选项"以外无删减）。</summary>
public enum TerminalMenuAction
{
    Copy = 0,
    Paste,
    SelectAll,
    Find,
    Interrupt,
    EndOfFile,
    DraftPaste,
    Command,
    ClearView,
    ScrollBottom,
    Reconnect,
    Settings,
}

public sealed record TerminalMenuItem(TerminalMenuAction Action, string Label, bool Enabled, bool Destructive = false);

/// <summary>
/// 菜单模型。`Label` 已翻译且**保证唯一**（`DisplayActionSheet` 只能按文本回传，
/// 重名会导致动作歧义 —— 桌面用 `MenuItem` 对象没有这个问题，移动端必须显式保证）。
/// <para>
/// **至多一项 <c>Destructive = true</c>**：MAUI 的 <c>DisplayActionSheet</c> 只有一个 destruction 槽，
/// 第二项危险动作若也标 Destructive 就会被装配层从 buttons 里过滤掉、彻底消失
/// （评审阻断项 3）。因此 12 项里只有"中断命令 (Ctrl+C)"占用 destruction 槽，
/// "结束输入 (Ctrl+D)"作为普通按钮保留，并在 UI 上仍用危险色（由 <c>TerminalMenuItem.Destructive</c>
/// 之外的 `Action` 判定，见 <c>MauiTerminalUiHost</c> 的注释）。
/// </para>
/// </summary>
public static class TerminalMenuModel
{
    /// <summary>菜单项总数（11 个 buttons + 1 个 destruction = 装配层必须完整呈现 12 项）。</summary>
    public const int ItemCount = 12;

    public static IReadOnlyList<TerminalMenuItem> Build(
        Func<string, string> translate,
        bool? hasSelection,
        bool connected,
        bool canReconnect)
    {
        ArgumentNullException.ThrowIfNull(translate);
        // hasSelection: true=有选区；false=确认无选区；null=未知（应用内长按拿不到同步值）→ 仍启用，点击后判定。
        bool copyEnabled = hasSelection != false;
        var items = new List<TerminalMenuItem>(ItemCount)
        {
            new(TerminalMenuAction.Copy, translate("复制"), copyEnabled),
            new(TerminalMenuAction.Paste, translate("粘贴"), connected),
            new(TerminalMenuAction.SelectAll, translate("全选"), true),
            new(TerminalMenuAction.Find, translate("查找…"), true),
            new(TerminalMenuAction.Interrupt, translate("中断命令 (Ctrl+C)"), connected, Destructive: true),
            new(TerminalMenuAction.EndOfFile, translate("结束输入 (Ctrl+D)"), connected),
            new(TerminalMenuAction.DraftPaste, translate("草稿粘贴…"), true),
            new(TerminalMenuAction.Command, translate("命令输入…"), true),
            new(TerminalMenuAction.ClearView, translate("清屏"), true),
            new(TerminalMenuAction.ScrollBottom, translate("滚动到底部"), true),
            new(TerminalMenuAction.Reconnect, translate("重新连接"), canReconnect),
            new(TerminalMenuAction.Settings, translate("选项…"), true),
        };
        return items;
    }

    /// <summary>唯一进入 <c>DisplayActionSheet</c> destruction 槽的项（null = 没有）。</summary>
    public static TerminalMenuItem? DestructiveItem(IReadOnlyList<TerminalMenuItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        TerminalMenuItem? found = null;
        foreach (TerminalMenuItem item in items)
        {
            if (!item.Destructive) continue;
            if (found is not null)
                throw new InvalidOperationException("终端菜单至多允许一项 Destructive（ActionSheet 只有一个 destruction 槽）。");
            found = item;
        }
        return found;
    }

    /// <summary>文本唯一性断言（UI 装配时调用一次；测试也断言）。</summary>
    public static bool HasUniqueLabels(IReadOnlyList<TerminalMenuItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (TerminalMenuItem item in items)
            if (!seen.Add(item.Label)) return false;
        return true;
    }
}
