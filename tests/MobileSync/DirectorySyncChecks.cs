using System.Text;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.SyncChecks;

/// <summary>T7 的全部断言。每个方法只依赖 T7 的纯托管层 + 假时钟 + 假 SFTP/终端。</summary>
internal static class DirectorySyncChecks
{
    internal static async Task RunAsync()
    {
        await OscSevenPriorityAndDedup();
        await PromptPathIdentityCorrection();
        TildeAndRelativeResolve();
        await EchoSuppression();
        await InjectionBlockedInAlternateScreen();
        await InjectionBlockedWhenNotAtPrompt();
        ShellQuoteSpecials();
        await DebounceCoalesces();
        await MultiTabIsolation();
        await SkipRestoredDirectory();
        await FollowSwitches();
        await UserInputClearsPending();
        await PathPolicyRejects();
        await ChattyPromptIgnoredAfterHook();
        await InactiveTabNeverInjects();
        await InstallHookGated();
        await NavigationRejectedStatus();
        await SendFailureReportsDisconnected();
        await AdapterWiring();
        Harness.Pass("DirectorySync: priority / tilde / echo / alt-screen / gate / quote / debounce / tabs / restore / hooks / adapter");
    }

    private static SftpTerminalSyncCoordinator NewCoordinator(FakeClock clock, out TabFixture tab,
        string? home = "/home/u", string? current = "/home/u", string? loginUser = "u")
    {
        var coordinator = new SftpTerminalSyncCoordinator(clock.Read);
        tab = new TabFixture("A", home, current, loginUser);
        coordinator.Attach(tab.Binding);
        coordinator.SetActive(tab.TabId);
        return coordinator;
    }

    // ① OSC 7 与 promptPath 的优先级、去重、去抖顺序。
    private static async Task OscSevenPriorityAndDedup()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId) ?? throw new Exception("tracker 缺失");

        var statuses = new List<SftpCdStatus>();
        coordinator.StatusChanged += (_, status) => statuses.Add(status);

        tab.Directories.Report("/var/log");
        Harness.Equal(1, coordinator.PendingCount, "OSC 7 应进入防抖队列");
        Harness.Equal(0, await coordinator.PumpAsync(CancellationToken.None), "窗口未到不得导航");

        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(1, await coordinator.PumpAsync(CancellationToken.None), "到期后导航一次");
        Harness.Sequence(new[] { "/var/log" }, tab.Navigator.Requests, "SFTP 跟到 /var/log");
        Harness.Sequence(new[] { SftpNavigationOrigin.Terminal }, tab.Navigator.Origins, "来源必须是 Terminal");
        Harness.Check(statuses.Contains(SftpCdStatus.FollowingTerminal), "应回报 FollowingTerminal");

        // 同一个路径的 promptPath 被 lastTerminalDirectory 去重。
        DirectoryReport duplicate = tracker.ReportPromptPath("u", "/var/log");
        Harness.Equal(DirectoryReportDecision.Ignored, duplicate.Decision, "重复路径必须去重");
        Harness.Equal(0, coordinator.PendingCount, "去重后不得入队");

        // 新路径的 promptPath 仍可用（未装 hook 时它是唯一来源）。
        tab.Directories.ReportPrompt("u", "/etc");
        Harness.Equal(1, coordinator.PendingCount, "新 promptPath 应入队");
        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(1, await coordinator.PumpAsync(CancellationToken.None), "promptPath 也能驱动");
        Harness.Sequence(new[] { "/var/log", "/etc" }, tab.Navigator.Requests, "两次导航");
        coordinator.Dispose();
    }

    // ② promptPath 的身份校正（桌面 SessionPane.xaml.cs:468-476 的三分支）。
    private static async Task PromptPathIdentityCorrection()
    {
        var clock = new FakeClock();
        var coordinator = new SftpTerminalSyncCoordinator(clock.Read);
        var tab = new TabFixture("A", "/home/deploy", "/home/deploy", "deploy");
        coordinator.Attach(tab.Binding);
        coordinator.SetActive("A");
        TerminalDirectoryTracker tracker = coordinator.GetTracker("A")!;

        Harness.Equal("/home/deploy/src", tracker.ReportPromptPath("deploy", "~/src").AbsolutePath, "登录用户 + ~ 展开");
        Harness.Equal("/root/tmp", tracker.ReportPromptPath("root", "~/tmp").AbsolutePath, "root + ~ 校正为 /root");
        Harness.Equal(DirectoryReportDecision.Ignored, tracker.ReportPromptPath("other", "~/x").Decision, "他人 + 相对路径丢弃");
        Harness.Equal("/srv/api", tracker.ReportPromptPath("other", "/srv/api").AbsolutePath, "他人 + 绝对路径采信");
        Harness.Equal("/opt", tracker.ReportPromptPath(string.Empty, "/opt").AbsolutePath, "空用户 + 绝对路径采信");
        await Task.CompletedTask;
        coordinator.Dispose();
    }

    // ③ ~ / 相对路径 / . 与 .. 折叠。
    private static void TildeAndRelativeResolve()
    {
        var tab = new TabFixture("A", "/home/u", "/srv/app", "u");
        var tracker = new TerminalDirectoryTracker("A");
        tracker.SetHomeDirectory(tab.Navigator.HomeDirectory);
        tracker.SetCurrentDirectory("/srv/app");

        Harness.Equal("/home/u", tracker.Resolve("~"), "~ 展开");
        Harness.Equal("/home/u/a/b", tracker.Resolve("~/a/b"), "~/ 展开");
        Harness.Equal("/srv/app/b/c", tracker.Resolve("a/../b/./c"), "相对路径 + 折叠");
        Harness.Equal("/srv", tracker.Resolve(".."), ".. 到父目录");
        Harness.Equal("/", tracker.Resolve("../../.."), ".. 到根不再退");
        Harness.Equal("/a/b", TerminalDirectoryTracker.Fold("//a//b/"), "重复斜杠折叠");

        var noHome = new TerminalDirectoryTracker("B");
        noHome.SetCurrentDirectory("/srv");
        Harness.Equal(null, noHome.Resolve("~/x"), "家目录未知时拒绝猜测");
        Harness.Equal(null, noHome.Resolve(null), "null 路径");
    }

    // ④ 防回环：SFTP → 终端 injection 的回显不得再驱动 SFTP。
    private static async Task EchoSuppression()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;

        tab.Directories.Report("/home/u");                                 // 与 current 相同 → 只提升门控
        Harness.Equal(TerminalPromptState.AtPrompt, tracker.Gate.State, "OSC 7 应提升到 AtPrompt");

        CdInjection injection = await coordinator.OnUserDirectoryAsync(tab.TabId, "/tmp", CancellationToken.None);
        Harness.Check(injection.Sent, "提示符上应放行");
        Harness.Sequence(new[] { " cd -- '/tmp'\r" }, tab.Sink.Sent, "命令形状与桌面一致");
        Harness.Equal("/tmp", tracker.PendingInjectionTarget, "记录等回显目标");
        Harness.Equal(TerminalPromptState.Busy, tracker.Gate.State, "注入后门控必须关门");

        // 终端回显同一条 cd → 只更新状态，不再驱动 SFTP。
        DirectoryReport echo = tracker.ReportWorkingDirectory("/tmp");
        Harness.Equal(DirectoryReportDecision.EchoSuppressed, echo.Decision, "回显必须被识别");
        Harness.Equal(0, coordinator.PendingCount, "回显不得入队");
        Harness.Equal(0, tab.Navigator.Requests.Count, "回显不得反向导航 SFTP");

        // 抑制只生效一次：下一条真实报告照常跟随。
        DirectoryReport next = tracker.ReportWorkingDirectory("/var");
        Harness.Equal(DirectoryReportDecision.FollowFiles, next.Decision, "后续报告恢复正常");
        await Task.CompletedTask;
        coordinator.Dispose();
    }

    // ⑤ alternate screen（vim/top/less）时绝不放行。
    private static async Task InjectionBlockedInAlternateScreen()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        tab.Directories.Report("/home/u");

        var statuses = new List<SftpCdStatus>();
        coordinator.StatusChanged += (_, status) => statuses.Add(status);

        tab.Sink.InAlternateScreen = true;
        CdInjection injection = await coordinator.OnUserDirectoryAsync(tab.TabId, "/tmp", CancellationToken.None);
        Harness.Equal(CdInjectionReason.AlternateScreen, injection.Reason, "alternate screen 必须拒绝");
        Harness.Equal(0, tab.Sink.Sent.Count, "一个字都不能写进 vim");
        Harness.Check(statuses.Contains(SftpCdStatus.TerminalBusy), "应回报终端忙碌");
        Harness.Equal(TerminalPromptState.AtPrompt, tracker.Gate.State, "被拒绝不得改变门控状态");

        Harness.Check(!tracker.TryBuildCd("/tmp", true).Sent, "Tracker 层同样拒绝");
        coordinator.Dispose();
    }

    // ⑥ 未在提示符（Unknown / Busy）时绝不注入。
    private static async Task InjectionBlockedWhenNotAtPrompt()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        var statuses = new List<SftpCdStatus>();
        coordinator.StatusChanged += (_, status) => statuses.Add(status);

        // 一条报告都还没收到 → Unknown → 拒绝。
        Harness.Equal(TerminalPromptState.Unknown, tracker.Gate.State, "初始必须是 Unknown");
        CdInjection blocked = await coordinator.OnUserDirectoryAsync(tab.TabId, "/srv", CancellationToken.None);
        Harness.Equal(CdInjectionReason.NotAtPrompt, blocked.Reason, "Unknown 必须拒绝");
        Harness.Equal(0, tab.Sink.Sent.Count, "不得发送");
        Harness.Check(statuses.Contains(SftpCdStatus.TerminalBusy), "应回报忙碌");

        // 收到 OSC 7 → AtPrompt → 放行一次。
        tab.Directories.Report("/home/u");
        CdInjection allowed = await coordinator.OnUserDirectoryAsync(tab.TabId, "/srv", CancellationToken.None);
        Harness.Check(allowed.Sent, "AtPrompt 应放行");
        Harness.Equal(1, tab.Sink.Sent.Count, "只发一条");

        // 用户开始输入（例如敲入 vim）→ 立即关门。
        tab.Input.Fire();
        Harness.Equal(TerminalPromptState.Busy, tracker.Gate.State, "用户输入必须关门");
        CdInjection afterInput = await coordinator.OnUserDirectoryAsync(tab.TabId, "/etc", CancellationToken.None);
        Harness.Equal(CdInjectionReason.NotAtPrompt, afterInput.Reason, "用户输入后的注入必须拒绝");
        Harness.Equal(1, tab.Sink.Sent.Count, "不得追加发送");
        coordinator.Dispose();
    }

    // ⑦ ShellQuote：空格 / 单引号 / 注入字符 / 换行 / 控制字符 / 非绝对路径。
    private static void ShellQuoteSpecials()
    {
        Harness.Check(PosixShellQuote.TryQuote("/a b", out string spaced), "空格应被接受");
        Harness.Equal("'/a b'", spaced, "空格包进单引号");

        Harness.Check(PosixShellQuote.TryQuote("/it's", out string quoted), "单引号应被转义");
        Harness.Equal("'/it'\\''s'", quoted, "单引号用 '\\'' 转义（与桌面同式）");

        Harness.Check(PosixShellQuote.TryQuote("/$(rm -rf /)", out string injected), "命令替换不是拒绝理由，而是被单引号中和");
        Harness.Equal("'/$(rm -rf /)'", injected, "单引号内不做命令替换");

        Harness.Check(PosixShellQuote.TryQuote("/x;rm -rf /", out string chained), "; 被中和");
        Harness.Equal("'/x;rm -rf /'", chained, "; 在单引号内是字面量");

        Harness.Check(!PosixShellQuote.TryQuote("/a\nb", out _), "换行必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote("/a\rb", out _), "回车必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote("/a\u0001b", out _), "控制字符必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote("/a\u001bb", out _), "ESC 必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote("/a\u007fb", out _), "DEL 必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote("relative/path", out _), "相对路径必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote("~/x", out _), "未展开的 ~ 必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote(string.Empty, out _), "空串必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote(null, out _), "null 必须拒绝");
        Harness.Check(!PosixShellQuote.TryQuote("/" + new string('x', TerminalPathPolicy.MaxPathLength), out _), "超长必须拒绝");

        Harness.Check(PosixShellQuote.TryBuildCd("/tmp/x y", out string command), "命令生成");
        Harness.Equal(" cd -- '/tmp/x y'\r", command, "前缀/引号/回车与桌面一致");
        Harness.Check(!PosixShellQuote.TryBuildCd("/bad\n", out string none), "非法路径不生成命令");
        Harness.Equal(string.Empty, none, "非法路径返回空命令");
    }

    // ⑧ 防抖：连续报告只导航最后一次。
    private static async Task DebounceCoalesces()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        tab.Directories.Report("/home/u");                     // 只提升门控，不入队

        tab.Directories.Report("/a");
        clock.Advance(50);
        tab.Directories.Report("/b");
        clock.Advance(50);
        tab.Directories.Report("/c");
        Harness.Equal(1, coordinator.PendingCount, "三条报告只保留一条待办");
        Harness.Equal(0, await coordinator.PumpAsync(CancellationToken.None), "窗口未到不导航");

        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(1, await coordinator.PumpAsync(CancellationToken.None), "到期只导航一次");
        Harness.Sequence(new[] { "/c" }, tab.Navigator.Requests, "中间目录被合并掉");
        coordinator.Dispose();
    }

    // ⑨ 多标签：不串台、切回后重新对齐。
    private static async Task MultiTabIsolation()
    {
        var clock = new FakeClock();
        var coordinator = new SftpTerminalSyncCoordinator(clock.Read);
        var a = new TabFixture("A", "/a", "/a", "u");
        var b = new TabFixture("B", "/b", "/b", "u");
        coordinator.Attach(a.Binding);
        coordinator.Attach(b.Binding);
        coordinator.SetActive("A");

        a.Directories.Report("/a/x");
        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(1, await coordinator.PumpAsync(CancellationToken.None), "A 活跃时导航 A");
        Harness.Sequence(new[] { "/a/x" }, a.Navigator.Requests, "A 收到导航");
        Harness.Equal(0, b.Navigator.Requests.Count, "B 不得被波及");

        // 切到 B：A 的待办作废，A 的新报告不入队。
        coordinator.SetActive("B");
        Harness.Equal(0, coordinator.PendingCount, "切标签清空待办");
        a.Directories.Report("/a/z");
        Harness.Equal(0, coordinator.PendingCount, "后台标签的报告不得入队");
        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(0, await coordinator.PumpAsync(CancellationToken.None), "后台标签不得导航");
        Harness.Equal(1, a.Navigator.Requests.Count, "A 仍只有首次导航");

        b.Directories.Report("/b/x");
        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(1, await coordinator.PumpAsync(CancellationToken.None), "B 活跃时导航 B");
        Harness.Sequence(new[] { "/b/x" }, b.Navigator.Requests, "B 收到导航");

        // 切回 A：用 A 最后一次已知目录重新对齐。
        coordinator.SetActive("A");
        Harness.Equal(1, coordinator.PendingCount, "切回后用 last 重新对齐");
        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(1, await coordinator.PumpAsync(CancellationToken.None), "对齐导航发起");
        Harness.Sequence(new[] { "/a/x", "/a/z" }, a.Navigator.Requests, "A 跟到最新目录");
        coordinator.Dispose();
    }

    // ⑩ 恢复现场：首条登录目录让位给保存的浏览路径。
    private static async Task SkipRestoredDirectory()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        coordinator.SetFollow(tab.TabId, followTerminal: false, followFiles: true);
        tracker.MarkRestoredDirectory("/saved");

        DirectoryReport first = tracker.ReportWorkingDirectory("/home/u");
        Harness.Equal(DirectoryReportDecision.Ignored, first.Decision, "首条登录目录必须跳过");
        Harness.Equal<string?>("/home/u", tracker.LastRawDirectory, "跳过时仍记录基线（桌面同）");
        Harness.Check(!tracker.AwaitingLoginDirectory, "跳过只发生一次");

        DirectoryReport second = tracker.ReportWorkingDirectory("/home/u/sub");
        Harness.Equal(DirectoryReportDecision.FollowFiles, second.Decision, "第二条正常跟随");
        Harness.Equal("/saved", tracker.TakeRestoredDirectory(), "保存的浏览路径可被消费一次");

        // 「跟随终端」开启时不跳过（用户意图优先，桌面同）。
        var other = new TabFixture("C", "/home/u", "/home/u", "u");
        coordinator.Attach(other.Binding);
        coordinator.SetActive("C");
        TerminalDirectoryTracker otherTracker = coordinator.GetTracker("C")!;
        otherTracker.MarkRestoredDirectory("/saved");
        otherTracker.SetConnected(true);
        Harness.Equal(DirectoryReportDecision.FollowFiles, otherTracker.ReportWorkingDirectory("/home/u").Decision,
            "FollowTerminal 开启时首条目录照常跟随");
        await Task.CompletedTask;
        coordinator.Dispose();
    }

    // ⑪ 两个开关的契约。
    private static async Task FollowSwitches()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        tab.Directories.Report("/home/u");

        coordinator.SetFollow(tab.TabId, followTerminal: true, followFiles: false);
        CdInjection disabled = await coordinator.TryInjectAsync(tab.TabId, "/tmp", CancellationToken.None);
        Harness.Equal(CdInjectionReason.FollowDisabled, disabled.Reason, "FollowFiles 关闭时不得注入");
        Harness.Equal(0, tab.Sink.Sent.Count, "不得发送");

        coordinator.SetFollow(tab.TabId, followTerminal: false, followFiles: false);
        DirectoryReport neither = tracker.ReportWorkingDirectory("/var");
        Harness.Equal(DirectoryReportDecision.Ignored, neither.Decision, "两个开关都关时不跟随");
        coordinator.Dispose();
    }

    // ⑫ 用户输入清掉「等回显」，避免误吞下一条真实报告。
    private static async Task UserInputClearsPending()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        tab.Directories.Report("/home/u");

        await coordinator.OnUserDirectoryAsync(tab.TabId, "/tmp", CancellationToken.None);
        Harness.Equal("/tmp", tracker.PendingInjectionTarget, "注入后有待回显目标");

        tab.Input.Fire();
        Harness.Equal(null, tracker.PendingInjectionTarget, "用户输入必须清掉等回显");
        coordinator.Dispose();
    }

    // ⑬ 路径校验（复用 T6 的 TerminalPathPolicy）。
    private static async Task PathPolicyRejects()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        tab.Directories.Report("/home/u");

        Harness.Equal(DirectoryReportDecision.Ignored, tracker.ReportWorkingDirectory("relative/path").Decision, "相对路径拒绝");
        Harness.Equal(DirectoryReportDecision.Ignored, tracker.ReportWorkingDirectory("/bad\u0001path").Decision, "控制字符拒绝");
        Harness.Equal(DirectoryReportDecision.Ignored,
            tracker.ReportWorkingDirectory("/" + new string('x', TerminalPathPolicy.MaxPathLength)).Decision, "超长拒绝");

        CdInjection relative = await coordinator.OnUserDirectoryAsync(tab.TabId, "relative", CancellationToken.None);
        Harness.Equal(CdInjectionReason.InvalidPath, relative.Reason, "非绝对路径拒绝注入");
        CdInjection empty = await coordinator.OnUserDirectoryAsync(tab.TabId, string.Empty, CancellationToken.None);
        Harness.Equal(CdInjectionReason.InvalidPath, empty.Reason, "空路径拒绝注入");
        Harness.Equal(0, tab.Sink.Sent.Count, "全部被拒，一个字都没发");
        coordinator.Dispose();
    }

    // ⑭ 装好 hook 后 promptPath 一律让位给 OSC 7（防抖动）。
    private static async Task ChattyPromptIgnoredAfterHook()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        tab.Directories.Report("/home/u");
        tracker.HookInstalled = true;

        Harness.Equal(DirectoryReportDecision.Ignored, tracker.ReportPromptPath("u", "/one").Decision, "hook 后 promptPath 忽略");
        Harness.Equal(DirectoryReportDecision.Ignored, tracker.ReportPromptPath("u", "/two").Decision, "hook 后 promptPath 忽略");
        Harness.Equal(0, coordinator.PendingCount, "不得入队");
        await Task.CompletedTask;
        coordinator.Dispose();
    }

    // ⑮ 非激活标签绝不注入。
    private static async Task InactiveTabNeverInjects()
    {
        var clock = new FakeClock();
        var coordinator = new SftpTerminalSyncCoordinator(clock.Read);
        var a = new TabFixture("A", "/a", "/a", "u");
        var b = new TabFixture("B", "/b", "/b", "u");
        coordinator.Attach(a.Binding);
        coordinator.Attach(b.Binding);
        coordinator.SetActive("A");
        b.Directories.Report("/b");                 // B 的 gate 被提升，但非激活不入队

        CdInjection injection = await coordinator.OnUserDirectoryAsync("B", "/tmp", CancellationToken.None);
        Harness.Equal(CdInjectionReason.InactiveTab, injection.Reason, "非激活标签必须拒绝");
        Harness.Equal(0, b.Sink.Sent.Count, "不得注入到后台标签");
        coordinator.Dispose();
    }

    // ⑯ hook 安装：允许 Unknown（否则标准 bash/zsh 永远发不出第一条 OSC 7），拒绝 Busy/alt/断开。
    private static async Task InstallHookGated()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        var statuses = new List<SftpCdStatus>();
        coordinator.StatusChanged += (_, status) => statuses.Add(status);

        // 关键：初始 Unknown 必须允许安装。桌面 FollowChanged 也只校验 shell 可用。
        Harness.Equal(TerminalPromptState.Unknown, tracker.Gate.State, "初始必须是 Unknown");
        CdInjection install = await coordinator.InstallHookAsync(tab.TabId, CancellationToken.None);
        Harness.Check(install.Sent, "Unknown 状态必须允许安装 hook（鸡生蛋）");
        Harness.Equal(TerminalDirectoryHook.InstallCommand + "\r", install.Command, "首次安装发完整脚本");
        Harness.Equal(1, tab.Sink.Sent.Count, "脚本只发一次");
        Harness.Check(tracker.HookInstalled, "安装后置位");
        Harness.Equal(TerminalPromptState.Busy, tracker.Gate.State, "安装后门控关门");

        // 第二次：已装 → 只发刷新命令（桌面 (hookInstalled ? " _sw_report_dir" : InstallHook)）。
        tab.Directories.Report("/home/u");                       // 新 OSC 7 → AtPrompt
        CdInjection refresh = await coordinator.InstallHookAsync(tab.TabId, CancellationToken.None);
        Harness.Check(refresh.Sent, "AtPrompt 下应允许刷新");
        Harness.Equal(TerminalDirectoryHook.RefreshCommand + "\r", refresh.Command, "已装时只发刷新命令");
        Harness.Equal(2, tab.Sink.Sent.Count, "刷新命令被发送");

        // alternate screen 拒绝。
        tab.Directories.Report("/home/u");
        tab.Sink.InAlternateScreen = true;
        CdInjection alt = await coordinator.InstallHookAsync(tab.TabId, CancellationToken.None);
        Harness.Equal(CdInjectionReason.AlternateScreen, alt.Reason, "alternate screen 拒绝安装");
        tab.Sink.InAlternateScreen = false;

        // 明确 Busy（用户已输入）拒绝。
        tab.Directories.Report("/home/u");
        tab.Input.Fire();
        CdInjection busy = await coordinator.InstallHookAsync(tab.TabId, CancellationToken.None);
        Harness.Equal(CdInjectionReason.NotAtPrompt, busy.Reason, "明确忙碌时拒绝安装");
        Harness.Check(statuses.Contains(SftpCdStatus.TerminalBusy), "忙碌回报");

        // 断开拒绝。
        tab.Sink.Connected = false;
        CdInjection offline = await coordinator.InstallHookAsync(tab.TabId, CancellationToken.None);
        Harness.Equal(CdInjectionReason.NotConnected, offline.Reason, "断开时拒绝");
        coordinator.Dispose();
    }

    // ⑰ 导航被拒/超时不改变 tracker 的基准，并把原因上报。
    private static async Task NavigationRejectedStatus()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        var statuses = new List<SftpCdStatus>();
        coordinator.StatusChanged += (_, status) => statuses.Add(status);

        tab.Navigator.Accept = false;
        tab.Directories.Report("/var");
        clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs);
        Harness.Equal(1, await coordinator.PumpAsync(CancellationToken.None), "尝试导航一次");
        Harness.Check(statuses.Contains(SftpCdStatus.NavigationRejected), "应回报被拒");
        Harness.Equal<string?>("/home/u", tracker.CurrentDirectory, "被拒时基准目录不变");
        coordinator.Dispose();
    }

    // ⑱ 发送通道抛 IO：报 NotConnected，而不是装作成功。
    private static async Task SendFailureReportsDisconnected()
    {
        var clock = new FakeClock();
        SftpTerminalSyncCoordinator coordinator = NewCoordinator(clock, out TabFixture tab);
        TerminalDirectoryTracker tracker = coordinator.GetTracker(tab.TabId)!;
        tab.Directories.Report("/home/u");
        var statuses = new List<SftpCdStatus>();
        coordinator.StatusChanged += (_, status) => statuses.Add(status);

        tab.Sink.ThrowOnSend = true;
        CdInjection injection = await coordinator.OnUserDirectoryAsync(tab.TabId, "/tmp", CancellationToken.None);
        Harness.Equal(CdInjectionReason.NotConnected, injection.Reason, "IO 失败必须回报 NotConnected");
        Harness.Check(statuses.Contains(SftpCdStatus.NotConnected), "状态条收到 NotConnected");
        Harness.Equal(null, tracker.PendingInjectionTarget, "失败不得留下等回显");
        coordinator.Dispose();
    }

    // ⑲ 适配器：只用 T5/T6 的真实构造函数与真实公共入口（不伪造 controller/router 成员）。
    private static async Task AdapterWiring()
    {
        var slot = new TerminalViewSlot();
        var view = new FakeView();
        view.MarkReady();
        slot.Replace(view);
        var factory = new FakeFactory();
        var ui = new FakeUi();
        var controller = new TerminalSessionController(
            factory,
            slot,
            (identity, previous, token) => HostKeyDecision.Save,
            credentials: null,
            ui: ui);
        var router = new TerminalUiCommandRouter(
            new FakeClipboard(),
            new FakeUiHost(),
            () => null,
            () => new TerminalMenuContext(Connected: true, CanReconnect: false));

        int posts = 0;
        var adapter = new TerminalSessionSyncAdapter(controller, router, action => { posts++; action(); });
        var paths = new List<string>();
        var prompts = new List<string>();
        int inputs = 0;
        adapter.WorkingDirectoryChanged += paths.Add;
        adapter.PromptPathChanged += (user, path) => prompts.Add(user + "@" + path);
        adapter.UserInputSent += () => inputs++;

        await controller.ConnectAsync(Fixture.Request(Fixture.Server()), CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Equal(TerminalSessionState.Connected, controller.State, "先连上，输入通道才存在");

        router.UpdateWorkingDirectory("/var/log");
        router.UpdatePromptPath("u", "~/src");
        Harness.Sequence(new[] { "/var/log" }, paths, "cwd 经 router 真实入口透传");
        Harness.Sequence(new[] { "u@~/src" }, prompts, "promptPath 经 router 真实入口透传");

        controller.OnInput(view, "ls\r");
        Harness.Equal(1, inputs, "xterm 输入必须触发 UserInputSent");
        Harness.Check(factory.Channel.Sent.Contains("ls\r"), "普通输入进 TrySend");

        controller.OnControl(view, '\u0003');
        await Harness.WaitUntilAsync(() => inputs == 2, "Ctrl+C 必须触发 UserInputSent").ConfigureAwait(false);
        Harness.Check(factory.Channel.Sent.Contains("\u0003"), "Ctrl+C 走 SendControlAsync");

        controller.OnInput(view, "\u0004");
        await Harness.WaitUntilAsync(() => inputs == 3, "Ctrl+D 必须触发 UserInputSent").ConfigureAwait(false);
        await Harness.WaitUntilAsync(() => view.ControlWritten.Contains('\u0004'), "controlWritten 下发")
            .ConfigureAwait(false);

        Harness.Check(adapter.Connected, "State=Connected 时 Connected=true");
        Harness.Check(!adapter.InAlternateScreen, "初始不在 alternate screen");
        await controller.Pump.WriteAsync(Encoding.UTF8.GetBytes("\u001b[?1049h"), CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Check(adapter.InAlternateScreen, "alternate screen 实时读取（?1049h）");

        // 注入不得被当成用户输入（否则会清掉"等回显"，防回环失效）。
        await adapter.SendTextAsync(" cd -- '/tmp'\r", CancellationToken.None).ConfigureAwait(false);
        Harness.Check(factory.Channel.Sent.Contains(" cd -- '/tmp'\r"), "注入透传到 channel");
        Harness.Equal(3, inputs, "注入不得计入 UserInputSent");
        Harness.Check(posts >= 5, "每个事件都经过主线程封送");

        adapter.Dispose();
        router.UpdateWorkingDirectory("/after");
        controller.OnInput(view, "x");
        Harness.Sequence(new[] { "/var/log" }, paths, "Dispose 后 cwd 不再透传");
        Harness.Equal(3, inputs, "Dispose 后输入不再透传");

        await controller.DisposeAsync().ConfigureAwait(false);
        Harness.Check(factory.Channel.Disposed, "控制器释放后通道必须释放");
    }
}
