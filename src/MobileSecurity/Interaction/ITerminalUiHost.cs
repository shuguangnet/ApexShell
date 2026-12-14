// src/MobileSecurity/Interaction/ITerminalUiHost.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>草稿弹窗的结果。<see cref="AppendReturn"/> 为 true 表示"粘贴并执行"。</summary>
public readonly record struct TerminalDraftResult(bool Confirmed, string Text, bool AppendReturn);

/// <summary>
/// T6 的 UI 宿主抽象（对话框/菜单/面板/状态条）。实现方在 `src/Mobile`，
/// 内部必须把每个调用切到主线程；本接口的调用方（<see cref="TerminalUiCommandRouter"/>）
/// 可能运行在 WebView 的桥线程上（T5 §1.3 已声明桥线程不保证主线程）。
/// </summary>
public interface ITerminalUiHost
{
    /// <summary>单行文本输入（查找）。返回 null = 用户取消。</summary>
    Task<string?> AskTextAsync(string title, string? seed, CancellationToken token);

    /// <summary>多行草稿编辑（含"粘贴并执行"开关）。</summary>
    Task<TerminalDraftResult> ShowDraftAsync(string? seed, CancellationToken token);

    /// <summary>系统 ActionSheet。返回 null = 取消。</summary>
    Task<TerminalMenuAction?> ShowMenuAsync(IReadOnlyList<TerminalMenuItem> items, CancellationToken token);

    /// <summary>3.5 秒自动消失的状态条（对应 terminal.js 的 <c>sendStatus</c> 时长）。</summary>
    Task ShowStatusAsync(string message, CancellationToken token);

    /// <summary>命令面板（历史 + 快捷命令 + 静态命令表）。</summary>
    Task ShowCommandPanelAsync(CancellationToken token);

    /// <summary>命令历史面板。</summary>
    Task ShowHistoryPanelAsync(CancellationToken token);

    /// <summary>字号/主题设置。</summary>
    Task ShowSettingsAsync(CancellationToken token);

    /// <summary>是/否确认（关闭标签、断开连接）。</summary>
    Task<bool> ConfirmAsync(string message, CancellationToken token);
}
