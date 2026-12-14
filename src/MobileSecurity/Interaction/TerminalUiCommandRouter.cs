// src/MobileSecurity/Interaction/TerminalUiCommandRouter.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>菜单的上下文（由宿主在打开菜单时提供，避免 router 持有会话状态）。</summary>
public readonly record struct TerminalMenuContext(bool Connected, bool CanReconnect);

/// <summary>
/// T5 <see cref="ITerminalUiCommands"/> 的实现：把 15 类上行里"不属于引擎"的 8 类
/// （copy/paste/draftPaste/terminalMenu/command/history/inputTooLong/shortcut）
/// 与 cwd/promptPath 转成可测的 UI 动作。
/// <para>
/// 线程：可能被 WebView 的桥线程调用（T5 §1.3）。本类**只**做纯逻辑 + 调用注入的抽象，
/// 所有线程切换在 <see cref="ITerminalUiHost"/> / <see cref="ITerminalClipboard"/> 的实现里。
/// </para>
/// </summary>
public sealed class TerminalUiCommandRouter : ITerminalUiCommands
{
    /// <summary>双通道长按去重窗口（terminal.js 的 contextmenu 与应用内长按可能同时到达）。</summary>
    public const long MenuDedupMs = 400;

    private readonly ITerminalClipboard clipboard;
    private readonly ITerminalUiHost host;
    private readonly Func<ITerminalUiDownlink?> downlink;
    private readonly Func<TerminalMenuContext> context;
    private readonly Func<Task>? reconnect;
    private readonly Func<string, string> translate;
    private readonly Func<long> clock;
    private long lastMenuAt = long.MinValue;

    public TerminalUiCommandRouter(
        ITerminalClipboard clipboard,
        ITerminalUiHost host,
        Func<ITerminalUiDownlink?> downlink,
        Func<TerminalMenuContext> context,
        Func<string, string>? translate = null,
        Func<Task>? reconnect = null,
        Func<long>? clock = null)
    {
        this.clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.downlink = downlink ?? throw new ArgumentNullException(nameof(downlink));
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.translate = translate ?? static value => value;
        this.reconnect = reconnect;
        // 可注入时钟：测试要精确断言 400ms 双通道去重（不依赖真实时间）。
        this.clock = clock ?? (static () => Environment.TickCount64);
    }

    /// <summary>工作目录事件钩子（T7 目录联动 / T8 文件浏览器 / T9 监控面板订阅；T6 不做消费）。</summary>
    public event Action<string>? WorkingDirectoryChanged;

    /// <summary>提示符路径事件钩子（同上）。</summary>
    public event Action<string, string>? PromptPathChanged;

    // ── ITerminalUiCommands（T5 的 10 个方法）──────────────────────────────

    public void ShowCopy(string selection) => Run(() => CopyAsync(selection, CancellationToken.None));

    public void ShowCommand() => Run(() => host.ShowCommandPanelAsync(CancellationToken.None));

    public void ShowHistory() => Run(() => host.ShowHistoryPanelAsync(CancellationToken.None));

    public void ShowDraftPaste() => Run(() => DraftAsync(CancellationToken.None));

    public void ShowPaste() => Run(() => PasteAsync(CancellationToken.None));

    /// <summary>
    /// 由 <c>terminal.js:197</c> 的 <c>terminalMenu{selected}</c> 触发 —— **已知**是否有选区。
    /// 应用内长按（拿不到同步选区）直接调 <see cref="ShowMenuAsync"/> 并传 <c>null</c>。
    /// </summary>
    public void ShowTerminalMenu(bool hasSelection) => Run(() => ShowMenuAsync(hasSelection, CancellationToken.None));

    public void ShowInputRejected() =>
        Run(() => host.ShowStatusAsync(translate("输入过长、队列已满或连接已断开，本次输入未发送。"), CancellationToken.None));

    public void RunShortcut(string action) => Run(() => ShortcutAsync(action, CancellationToken.None));

    public void UpdateWorkingDirectory(string path)
    {
        if (!TerminalPathPolicy.IsValid(path)) return;
        WorkingDirectoryChanged?.Invoke(path);
    }

    public void UpdatePromptPath(string user, string path)
    {
        if (!TerminalPathPolicy.IsValid(path)) return;
        if (string.IsNullOrEmpty(user) || user.Length > 128) return;
        PromptPathChanged?.Invoke(user, path);
    }

    // ── 具体动作（全部可测）───────────────────────────────────────────────

    /// <summary>应用内长按入口（未知选区）。</summary>
    public Task ShowMenuAsync(CancellationToken token) => ShowMenuAsync(null, token);

    public async Task ShowMenuAsync(bool? hasSelection, CancellationToken token)
    {
        long now = clock();
        // 双通道去重：terminal.js 的 contextmenu 与应用内长按可能在同一手势里先后到达。
        if (now - lastMenuAt < MenuDedupMs) return;
        lastMenuAt = now;

        TerminalMenuContext state = context();
        IReadOnlyList<TerminalMenuItem> items = TerminalMenuModel.Build(
            translate, hasSelection, state.Connected, state.CanReconnect);
        if (!TerminalMenuModel.HasUniqueLabels(items))
            throw new InvalidOperationException("终端菜单文本必须唯一（ActionSheet 只能按文本回传）。");

        TerminalMenuAction? choice = await host.ShowMenuAsync(items, token).ConfigureAwait(false);
        if (choice is not { } action) return;
        await ExecuteAsync(action, token).ConfigureAwait(false);
    }

    public async Task ExecuteAsync(TerminalMenuAction action, CancellationToken token)
    {
        ITerminalUiDownlink? link = downlink();
        switch (action)
        {
            case TerminalMenuAction.Copy:
                if (link is null) { await StatusAsync(translate("终端页面尚未就绪。"), token).ConfigureAwait(false); return; }
                await link.CopySelectionAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.Paste:
                await PasteAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.SelectAll:
                if (link is null) return;
                await link.SelectAllAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.Find:
                await FindAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.Interrupt:
                await SendControlAsync('\u0003', token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.EndOfFile:
                await SendControlAsync('\u0004', token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.DraftPaste:
                await DraftAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.Command:
                await host.ShowCommandPanelAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.ClearView:
                if (link is null) return;
                await link.ClearViewAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.ScrollBottom:
                if (link is null) return;
                await link.ScrollToBottomAsync(token).ConfigureAwait(false);
                return;
            case TerminalMenuAction.Reconnect:
                if (reconnect is not null) await reconnect().ConfigureAwait(false);
                return;
            case TerminalMenuAction.Settings:
                await host.ShowSettingsAsync(token).ConfigureAwait(false);
                return;
            default:
                return;
        }
    }

    // 控制字符与原始文本由宿主注入（router 不持有 controller，保持纯逻辑可测）。
    /// <summary>Ctrl+C / Ctrl+D 的发送器（MAUI 层注入 <c>controller.SendControlAsync</c>）。</summary>
    public Func<char, CancellationToken, Task>? ControlSender { get; init; }

    /// <summary>
    /// 原始文本发送器（MAUI 层注入 <c>controller.SendTextAsync</c>）。
    /// <para>
    /// **必须与 <see cref="ITerminalUiDownlink.PasteAsync"/> 区分**：<c>paste</c> 走
    /// <c>terminal.paste()</c>，在 <c>?2004h</c>（bracketed paste）下会被包进
    /// <c>ESC[200~ … ESC[201~</c>；而"粘贴并执行"的回车必须落在包裹之外，否则远端 shell
    /// 只看到被转义的字面 <c>\r</c>，命令不会执行（评审阻断项 2）。
    /// </para>
    /// </summary>
    public Func<string, CancellationToken, Task>? RawSender { get; init; }

    private Task SendControlAsync(char control, CancellationToken token) =>
        ControlSender is { } sender ? sender(control, token) : Task.CompletedTask;

    private Task SendRawAsync(string text, CancellationToken token) =>
        RawSender is { } sender ? sender(text, token) : Task.CompletedTask;

    private async Task CopyAsync(string? selection, CancellationToken token)
    {
        if (!TerminalClipboardPolicy.TryNormalizeCopy(selection, out string value))
        {
            await StatusAsync(translate("没有可复制的内容。"), token).ConfigureAwait(false);
            return;
        }
        await clipboard.WriteTextAsync(value, token).ConfigureAwait(false);
        await StatusAsync(translate("已复制。"), token).ConfigureAwait(false);
    }

    public async Task PasteAsync(CancellationToken token)
    {
        ITerminalUiDownlink? link = downlink();
        if (link is null)
        {
            await StatusAsync(translate("终端页面尚未就绪。"), token).ConfigureAwait(false);
            return;
        }
        string? text = await clipboard.ReadTextAsync(token).ConfigureAwait(false);
        if (!TerminalClipboardPolicy.TryPreparePaste(text, out string prepared, out bool stripped))
        {
            await StatusAsync(
                string.IsNullOrEmpty(text) ? translate("剪贴板为空。") : translate("剪贴板内容过长或不可粘贴。"),
                token).ConfigureAwait(false);
            return;
        }
        await link.PasteAsync(prepared, token).ConfigureAwait(false);
        if (stripped) await StatusAsync(translate("已粘贴，未发送结尾换行。"), token).ConfigureAwait(false);
    }

    public async Task DraftAsync(CancellationToken token)
    {
        TerminalDraftResult result = await host.ShowDraftAsync(null, token).ConfigureAwait(false);
        if (!result.Confirmed) return;
        if (!TerminalDraftPastePolicy.TryBuild(result.Text, result.AppendReturn, out TerminalDraft draft, out string? error))
        {
            await StatusAsync(translate(error ?? "草稿不可发送。"), token).ConfigureAwait(false);
            return;
        }
        ITerminalUiDownlink? link = downlink();
        if (link is null)
        {
            await StatusAsync(translate("终端页面尚未就绪。"), token).ConfigureAwait(false);
            return;
        }
        await link.PasteAsync(draft.Text, token).ConfigureAwait(false);
        if (draft.AppendReturn)
        {
            // 回车必须在 bracketed paste **之外**发送：
            //   ✔ RawSender → controller.SendTextAsync("\r") → TerminalInputQueue.TrySend
            //   ✘ link.PasteAsync("\r") → terminal.paste() 会包 ESC[200~ … ESC[201~，远端不执行
            if (RawSender is null)
            {
                await StatusAsync(translate("无法发送回车：终端通道未就绪。"), token).ConfigureAwait(false);
                return;
            }
            await SendRawAsync("\r", token).ConfigureAwait(false);
        }
    }

    public async Task FindAsync(CancellationToken token)
    {
        ITerminalUiDownlink? link = downlink();
        if (link is null) return;
        string? needle = await host.AskTextAsync(translate("在终端中查找"), null, token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(needle)) return;
        await link.FindAsync(needle, token).ConfigureAwait(false);
    }

    private async Task ShortcutAsync(string action, CancellationToken token)
    {
        switch (action)
        {
            case "copy":
                {
                    ITerminalUiDownlink? link = downlink();
                    if (link is not null) await link.CopySelectionAsync(token).ConfigureAwait(false);
                    return;
                }
            case "paste":
                await PasteAsync(token).ConfigureAwait(false);
                return;
            case "find":
                await FindAsync(token).ConfigureAwait(false);
                return;
            case "reconnect":
                if (reconnect is not null) await reconnect().ConfigureAwait(false);
                return;
            default:
                await StatusAsync(translate("这个快捷键在移动端不可用。"), token).ConfigureAwait(false);
                return;
        }
    }

    private Task StatusAsync(string message, CancellationToken token) => host.ShowStatusAsync(message, token);

    /// <summary>
    /// 把异步动作安全地"发射"出去：所有异常都降级成状态条提示，
    /// 绝不让桥线程/UI 线程收到未观察的异常（T5 §1.3 的硬约束）。
    /// </summary>
    private void Run(Func<Task> action)
    {
        _ = ExecuteGuardedAsync(action);
    }

    private async Task ExecuteGuardedAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                      or InvalidOperationException or NotSupportedException
                                      or OperationCanceledException or TimeoutException)
        {
            try
            {
                await host.ShowStatusAsync(translate("终端操作暂时无法完成。"), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 状态条也失败时静默：UI 已经不可用，再抛只会崩桥线程。
            }
        }
    }
}
