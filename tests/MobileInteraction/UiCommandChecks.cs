// tests/MobileInteraction/UiCommandChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class UiCommandChecks
{
    internal static async Task RunAsync()
    {
        await CopyWritesClipboard();
        await CopyRejectsEmptyAndOversize();
        await PasteStripsTrailingNewline();
        await PasteRejectsEmptyClipboard();
        await DraftCancelSendsNothing();
        await DraftAppendReturnUsesRawSender();
        await DraftAppendReturnWithoutRawSenderReportsStatus();
        await MenuDedupWindow();
        await MenuCopyAndInterruptDispatch();
        await ShortcutRouting();
        await InputRejectedMessage();
        await WorkingDirectoryHooks();
        MenuLabelsAreUnique();
        Harness.Pass("UiCommands: copy / paste / draft / menu / shortcut / rejected / hooks / unique labels");
    }

    private static (TerminalUiCommandRouter Router, FakeClipboard Clipboard, FakeUiHost Host, FakeDownlink Link,
        FakeCommandSender Sender) Build(Func<long>? clock = null)
    {
        var clipboard = new FakeClipboard();
        var host = new FakeUiHost();
        var link = new FakeDownlink();
        var sender = new FakeCommandSender();
        var router = new TerminalUiCommandRouter(
            clipboard,
            host,
            () => link,
            () => new TerminalMenuContext(Connected: true, CanReconnect: true),
            clock: clock)
        {
            ControlSender = (control, token) =>
            {
                sender.Sent.Add(control.ToString());
                return Task.CompletedTask;
            },
            // 回车走 RawSender（controller.SendTextAsync），不走 bracketed paste。
            RawSender = (text, token) => sender.SendAsync(text, token),
        };
        return (router, clipboard, host, link, sender);
    }

    private static async Task CopyWritesClipboard()
    {
        var (router, clipboard, host, _, _) = Build();
        router.ShowCopy("line1\r\nline2");
        await WaitAsync(() => clipboard.Writes.Count == 1, "复制应写剪贴板");
        Harness.Equal("line1\nline2", clipboard.Writes[0], "CRLF 规范化为 LF");
        await WaitAsync(() => host.Statuses.Count == 1, "复制后应有状态提示");
    }

    private static async Task CopyRejectsEmptyAndOversize()
    {
        var (router, clipboard, host, _, _) = Build();
        router.ShowCopy("");
        await WaitAsync(() => host.Statuses.Count == 1, "空选区应提示");
        Harness.Equal(0, clipboard.Writes.Count, "空选区不写剪贴板");

        router.ShowCopy(new string('a', TerminalClipboardPolicy.MaxCopyCharacters + 1));
        await WaitAsync(() => host.Statuses.Count == 2, "超长选区应提示");
        Harness.Equal(0, clipboard.Writes.Count, "超长不写剪贴板");
    }

    private static async Task PasteStripsTrailingNewline()
    {
        var (router, clipboard, host, link, _) = Build();
        clipboard.Text = "ls -la\r\n";
        router.ShowPaste();
        await WaitAsync(() => link.Pastes.Count == 1, "粘贴应下行 paste");
        Harness.Equal("ls -la", link.Pastes[0], "结尾换行被剥离");
        await WaitAsync(() => host.Statuses.Any(x => x.Contains("未发送结尾换行", StringComparison.Ordinal)),
            "应提示未发送换行");
    }

    private static async Task PasteRejectsEmptyClipboard()
    {
        var (router, clipboard, host, link, _) = Build();
        clipboard.Text = null;
        router.ShowPaste();
        await WaitAsync(() => host.Statuses.Count == 1, "空剪贴板应提示");
        Harness.Equal(0, link.Pastes.Count, "空剪贴板不下行 paste");
    }

    private static async Task DraftCancelSendsNothing()
    {
        var (router, _, host, link, _) = Build();
        host.Drafts.Enqueue(new TerminalDraftResult(false, "rm -rf /", false));
        router.ShowDraftPaste();
        await WaitAsync(() => host.Drafts.Count == 0, "草稿弹窗已被消费");
        await Task.Delay(20);
        Harness.Equal(0, link.Pastes.Count, "取消不发送任何东西");
    }

    private static async Task DraftAppendReturnUsesRawSender()
    {
        var (router, _, host, link, sender) = Build();
        host.Drafts.Enqueue(new TerminalDraftResult(true, "echo hi\n", true));
        router.ShowDraftPaste();
        // 文本只走一次 terminal.paste（bracketed paste）；
        // 回车必须走 RawSender，否则 ?2004h 下会被 ESC[200~ … ESC[201~ 包住 → 远端不执行。
        await WaitAsync(() => sender.Raw.Count == 1, "回车经 RawSender 发送");
        Harness.Equal(1, link.Pastes.Count, "文本只下行一次 paste");
        Harness.Equal("echo hi", link.Pastes[0], "草稿去掉尾部换行");
        Harness.Equal("\r", sender.Raw[0], "回车在 bracketed paste 之外");
        Harness.Equal(0, link.Pastes.Count - 1, "回车不得出现在 PasteAsync 通道里");
    }

    private static async Task DraftAppendReturnWithoutRawSenderReportsStatus()
    {
        // 没有 RawSender（视图未就绪）时必须给出状态提示，而不是假装"已执行"。
        var clipboard = new FakeClipboard();
        var host = new FakeUiHost();
        var link = new FakeDownlink();
        var router = new TerminalUiCommandRouter(
            clipboard, host, () => link, () => new TerminalMenuContext(true, true));
        host.Drafts.Enqueue(new TerminalDraftResult(true, "echo hi", true));
        router.ShowDraftPaste();
        await WaitAsync(() => host.Statuses.Any(x => x.Contains("无法发送回车", StringComparison.Ordinal)),
            "缺少 RawSender 时必须提示");
        Harness.Equal(1, link.Pastes.Count, "文本仍然粘贴");
    }

    private static async Task MenuDedupWindow()
    {
        long now = 1000;
        var (router, _, host, _, _) = Build(() => now);
        host.Menus.Enqueue(null);
        await router.ShowMenuAsync(true, CancellationToken.None);
        now += TerminalUiCommandRouter.MenuDedupMs - 1;
        await router.ShowMenuAsync(true, CancellationToken.None);
        Harness.Equal(1, host.MenuRequests.Count, "窗口内第二次菜单被吞掉");
        now += 1;
        await router.ShowMenuAsync(true, CancellationToken.None);
        Harness.Equal(2, host.MenuRequests.Count, "窗口外允许再次打开");
    }

    private static async Task MenuCopyAndInterruptDispatch()
    {
        long now = 0;
        var (router, _, host, link, sender) = Build(() => now += 1000);
        host.Menus.Enqueue(TerminalMenuAction.Copy);
        await router.ShowMenuAsync(true, CancellationToken.None);
        Harness.Equal(1, link.Copies, "菜单复制 → 下行 copy");

        host.Menus.Enqueue(TerminalMenuAction.Interrupt);
        await router.ShowMenuAsync(false, CancellationToken.None);
        Harness.Equal("\u0003", sender.Sent.Last(), "菜单中断 → 控制字符");

        host.Menus.Enqueue(TerminalMenuAction.ClearView);
        await router.ShowMenuAsync(false, CancellationToken.None);
        Harness.Equal(1, link.Clears, "清屏 → 下行 clearView");
    }

    private static async Task ShortcutRouting()
    {
        int reconnects = 0;
        var clipboard = new FakeClipboard();
        var host = new FakeUiHost();
        var link = new FakeDownlink();
        var router = new TerminalUiCommandRouter(
            clipboard, host, () => link, () => new TerminalMenuContext(true, true),
            reconnect: () => { reconnects++; return Task.CompletedTask; });
        router.RunShortcut("reconnect");
        await WaitAsync(() => reconnects == 1, "reconnect 被调用");
        router.RunShortcut("copy");
        await WaitAsync(() => link.Copies == 1, "copy 走下行");
        router.RunShortcut("bogus");
        await WaitAsync(() => host.Statuses.Any(x => x.Contains("不可用", StringComparison.Ordinal)), "未知动作提示");
    }

    private static async Task InputRejectedMessage()
    {
        var (router, _, host, _, _) = Build();
        router.ShowInputRejected();
        await WaitAsync(() => host.Statuses.Count == 1, "被拒提示");
        Harness.Equal("输入过长、队列已满或连接已断开，本次输入未发送。", host.Statuses[0], "与桌面同文案");
    }

    private static async Task WorkingDirectoryHooks()
    {
        var (router, _, _, _, _) = Build();
        var paths = new List<string>();
        var prompts = new List<string>();
        router.WorkingDirectoryChanged += paths.Add;
        router.PromptPathChanged += (user, path) => prompts.Add(user + "@" + path);

        router.UpdateWorkingDirectory("/var/log");
        router.UpdateWorkingDirectory("relative");
        router.UpdateWorkingDirectory("/bad\u0001path");
        router.UpdateWorkingDirectory("/" + new string('x', 9000));
        Harness.Sequence(new[] { "/var/log" }, paths, "只接受绝对路径且无控制字符");

        router.UpdatePromptPath("root", "~/project");
        router.UpdatePromptPath("root", "nope");
        router.UpdatePromptPath("", "/tmp");
        Harness.Sequence(new[] { "root@~/project" }, prompts, "提示符路径校验");
    }

    private static void MenuLabelsAreUnique()
    {
        IReadOnlyList<TerminalMenuItem> items = TerminalMenuModel.Build(
            value => value, hasSelection: true, connected: true, canReconnect: false);
        Harness.Check(TerminalMenuModel.HasUniqueLabels(items), "菜单文案唯一");
        Harness.Check(items.Single(x => x.Action == TerminalMenuAction.Copy).Enabled, "有选区时复制启用");
        Harness.Check(!items.Single(x => x.Action == TerminalMenuAction.Reconnect).Enabled, "不可重连时禁用");
        IReadOnlyList<TerminalMenuItem> unknownSelection = TerminalMenuModel.Build(
            value => value, hasSelection: null, connected: true, canReconnect: true);
        Harness.Check(unknownSelection.Single(x => x.Action == TerminalMenuAction.Copy).Enabled,
            "选区未知时复制仍启用（点击后判定）");

        // 评审阻断项 3：Ctrl+D 必须留在 buttons 里，不能被 destruction 槽吞掉。
        Harness.Equal(TerminalMenuModel.ItemCount, items.Count, "已连接时 12 项全部存在");
        Harness.Check(items.Single(x => x.Action == TerminalMenuAction.EndOfFile).Enabled,
            "已连接时 Ctrl+D 项必须启用且存在");
        Harness.Check(!items.Single(x => x.Action == TerminalMenuAction.EndOfFile).Destructive,
            "Ctrl+D 不得标 Destructive（否则会被 ActionSheet 装配层过滤）");
        TerminalMenuItem? destruction = TerminalMenuModel.DestructiveItem(items);
        Harness.Check(destruction is not null && destruction.Action == TerminalMenuAction.Interrupt,
            "唯一 destruction 槽是 Ctrl+C");

        var duplicated = new List<TerminalMenuItem>
        {
            new(TerminalMenuAction.Copy, "复制", true),
            new(TerminalMenuAction.Paste, "复制", true),
        };
        Harness.Check(!TerminalMenuModel.HasUniqueLabels(duplicated), "重复文案必须被识别");

        var twoDestructive = new List<TerminalMenuItem>
        {
            new(TerminalMenuAction.Interrupt, "中断", true, Destructive: true),
            new(TerminalMenuAction.EndOfFile, "结束", true, Destructive: true),
        };
        Harness.Throws<InvalidOperationException>(
            () => TerminalMenuModel.DestructiveItem(twoDestructive), "两项 Destructive 必须被拒绝");
    }

    private static async Task WaitAsync(Func<bool> condition, string message)
    {
        for (int waited = 0; waited < 3000; waited += 10)
        {
            if (condition()) { Harness.Check(true, message); return; }
            await Task.Delay(10).ConfigureAwait(false);
        }
        throw new Exception("FAIL: " + message + " (timeout 3000ms)");
    }
}
