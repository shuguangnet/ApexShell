using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.FilesChecks;

/// <summary>
/// <c>ISftpDirectoryNavigator</c> 的实现断言（T7 §3.1 的三个成员 + 本 T8 的串行/超时/筛选）。
/// </summary>
internal static class DirectoryNavigatorChecks
{
    internal static async Task RunAsync()
    {
        await SerializesAndCoalescesAsync().ConfigureAwait(false);
        await SupersededNavigationSkipsRemoteCallAsync().ConfigureAwait(false);
        await TimeoutMapsToFalseAsync().ConfigureAwait(false);
        await RejectedDirectoryKeepsStateAsync().ConfigureAwait(false);
        await ReporterOriginsAreCorrectAsync().ConfigureAwait(false);
        await FilterAndSortStaysLocalAsync().ConfigureAwait(false);
        await HomeAndTildeAsync().ConfigureAwait(false);
        await LazyOpenOnceAsync().ConfigureAwait(false);
        await NotConnectedMapsToFalseAsync().ConfigureAwait(false);
        await MultiTabIsolationAsync().ConfigureAwait(false);
        Harness.Pass("SftpDirectoryNavigator");
    }

    /// <summary>乱序防护：三条请求连发，只对"第一条 + 最后一条"打远端，最终目录 = 最后一条。</summary>
    private static async Task SerializesAndCoalescesAsync()
    {
        var session = new FakeFileSession();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ListHandler = async (path, token) =>
        {
            if (path == "/a") await gate.Task.WaitAsync(token).ConfigureAwait(false);
            return [FakeFileSession.Folder(path + "/x")];
        };

        var sessions = new FakeSessions("tab-1", session);
        var reporter = new RecordingReporter();
        using var navigator = new SftpDirectoryNavigator(sessions, reporter);

        Task<bool> first = navigator.NavigateAsync("/a", SftpNavigationOrigin.User, CancellationToken.None);
        await Harness.WaitUntilAsync(() => session.Listed.Count == 1, "第一条导航应立刻进入远端读取");

        Task<bool> second = navigator.NavigateAsync("/b", SftpNavigationOrigin.User, CancellationToken.None);
        Task<bool> third = navigator.NavigateAsync("/c", SftpNavigationOrigin.User, CancellationToken.None);
        gate.SetResult();

        Harness.Check(await first.ConfigureAwait(false), "第一条导航成功");
        Harness.Check(await second.ConfigureAwait(false), "被取代的导航返回 true（不把面板带到错误位置）");
        Harness.Check(await third.ConfigureAwait(false), "最后一条导航成功");

        Harness.Sequence(["/a", "/c"], session.Listed, "被取代的 /b 不再打远端往返");
        Harness.Equal("/c", navigator.CurrentDirectory, "最终目录 = 最后一次请求");
        Harness.Equal(2L, navigator.NavigationCount, "只发生 2 次远端列表");
        Harness.Sequence([("tab-1", "/a"), ("tab-1", "/c")],
            reporter.User.Select(x => (x.TabId, x.Path)), "只有真正移动的导航才回报（不回报被取代的）");
    }

    /// <summary>排队期被取代：不打远端、也不改变 CurrentDirectory。</summary>
    private static async Task SupersededNavigationSkipsRemoteCallAsync()
    {
        var session = new FakeFileSession();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        session.ListHandler = async (path, token) =>
        {
            Interlocked.Increment(ref calls);
            if (path == "/hold") await gate.Task.WaitAsync(token).ConfigureAwait(false);
            return [];
        };

        var sessions = new FakeSessions("tab-1", session);
        using var navigator = new SftpDirectoryNavigator(sessions, reporter: null);

        Task<bool> holding = navigator.NavigateAsync("/hold", SftpNavigationOrigin.Terminal, CancellationToken.None);
        await Harness.WaitUntilAsync(() => Volatile.Read(ref calls) == 1, "第一条导航进入远端读取");
        Task<bool> queued = navigator.NavigateAsync("/queued", SftpNavigationOrigin.Terminal, CancellationToken.None);
        Task<bool> last = navigator.NavigateAsync("/last", SftpNavigationOrigin.Terminal, CancellationToken.None);
        gate.SetResult();

        await holding.ConfigureAwait(false);
        Harness.Check(await queued.ConfigureAwait(false), "被取代的排队请求返回 true");
        await last.ConfigureAwait(false);
        Harness.Sequence(["/hold", "/last"], session.Listed, "排队期被取代的请求没有打远端");
        Harness.Equal("/last", navigator.CurrentDirectory, "最终目录正确");
    }

    /// <summary>40 s 超时（测试注入 20 ms）：返回 false + Timeout，目录与列表保持不变。</summary>
    private static async Task TimeoutMapsToFalseAsync()
    {
        var session = new FakeFileSession();
        session.ListHandler = async (path, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            return [];
        };

        using var navigator = new SftpDirectoryNavigator(
            new FakeSessions("tab-1", session), reporter: null, timeout: TimeSpan.FromMilliseconds(20));

        Harness.Check(!await navigator.NavigateAsync("/slow", SftpNavigationOrigin.Terminal, CancellationToken.None)
            .ConfigureAwait(false), "超时返回 false");
        Harness.Equal(SftpNavigationFailureKind.Timeout, navigator.LastFailure!.Kind, "失败分类为 Timeout");
        Harness.Check(navigator.CurrentDirectory is null, "超时不改变当前目录");
        Harness.Equal(0, navigator.Entries.Count, "超时不产生条目");
        Harness.Check(navigator.HomeDirectory is null, "超时后家目录缓存被清空（通道已丢弃）");
    }

    /// <summary>目录不可达：保留上一次的目录与条目（桌面 catch 分支会把位置栏还原）。</summary>
    private static async Task RejectedDirectoryKeepsStateAsync()
    {
        var session = new FakeFileSession();
        session.Entries = [FakeFileSession.File("/home/u/a.txt", 10)];
        session.ListHandler = (path, token) => path == "/nope"
            ? throw new IOException("无权限")
            : Task.FromResult<IReadOnlyList<RemoteEntry>>([FakeFileSession.File("/home/u/a.txt", 10)]);

        using var navigator = new SftpDirectoryNavigator(new FakeSessions("tab-1", session), reporter: null);
        Harness.Check(await navigator.NavigateAsync("/home/u", SftpNavigationOrigin.Terminal, CancellationToken.None)
            .ConfigureAwait(false), "第一次导航成功");
        Harness.Check(!await navigator.NavigateAsync("/nope", SftpNavigationOrigin.Terminal, CancellationToken.None)
            .ConfigureAwait(false), "不可达目录返回 false");
        Harness.Equal(SftpNavigationFailureKind.Rejected, navigator.LastFailure!.Kind, "失败分类为 Rejected");
        Harness.Equal("/home/u", navigator.CurrentDirectory, "当前目录保持上一次的值");
        Harness.Equal(1, navigator.Entries.Count, "条目保留");
        Harness.Equal("无权限", navigator.LastFailure?.Message, "上报原始错误文本");
    }

    /// <summary>来源到回报器的映射：Terminal 只同步；User 才允许反向 cd。</summary>
    private static async Task ReporterOriginsAreCorrectAsync()
    {
        var session = new FakeFileSession();
        session.Entries = [];
        var reporter = new RecordingReporter();
        using var navigator = new SftpDirectoryNavigator(new FakeSessions("tab-9", session), reporter);

        await navigator.NavigateAsync("/var/log", SftpNavigationOrigin.Terminal, CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Sequence([("tab-9", "/var/log")], reporter.Terminal.Select(x => (x.TabId, x.Path!)),
            "Terminal 来源只调 OnNavigatedByTerminal");
        Harness.Equal(0, reporter.User.Count, "Terminal 来源绝不触发用户路径（防回环第一道闸）");

        await navigator.NavigateAsync("/etc", SftpNavigationOrigin.User, CancellationToken.None).ConfigureAwait(false);
        Harness.Sequence([("tab-9", "/etc")], reporter.User.Select(x => (x.TabId, x.Path)),
            "User 来源调 OnNavigatedByUserAsync");
        Harness.Equal(1, reporter.Terminal.Count, "User 来源不调 OnNavigatedByTerminal");

        // 回报异常不影响导航结果（注入被拒只是终端没跟过去）。
        reporter.Error = new IOException("终端忙碌");
        Harness.Check(await navigator.NavigateAsync("/tmp", SftpNavigationOrigin.User, CancellationToken.None)
            .ConfigureAwait(false), "回报失败时导航仍成功");
        Harness.Equal("/tmp", navigator.CurrentDirectory, "目录仍然切换");
        Harness.Equal("终端忙碌", navigator.LastSyncError, "回报失败被记录");

        // 刷新不回报（否则一次下拉刷新会注入一条 cd）。
        reporter.Error = null;
        reporter.User.Clear();
        await navigator.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(0, reporter.User.Count, "RefreshAsync 不触发用户回报");
    }

    /// <summary>筛选/排序/隐藏开关全部本地完成，不产生新的远端列表请求。</summary>
    private static async Task FilterAndSortStaysLocalAsync()
    {
        var session = new FakeFileSession();
        session.Entries =
        [
            FakeFileSession.Folder("/d/b"),
            FakeFileSession.File("/d/a.txt", 5),
            FakeFileSession.File("/d/.hidden", 1),
            FakeFileSession.File("/d/c.bin", 900),
        ];
        using var navigator = new SftpDirectoryNavigator(new FakeSessions("tab-1", session), reporter: null);
        await navigator.NavigateAsync("/d", SftpNavigationOrigin.Terminal, CancellationToken.None).ConfigureAwait(false);

        Harness.Sequence(["b"], navigator.Entries.Select(x => x.Name), "默认隐藏点文件，目录优先");
        Harness.Equal(4, navigator.TotalCount, "TotalCount 是原始条目数");

        int before = session.Listed.Count;
        navigator.SetOptions(new SftpListingOptions(ShowHidden: true));
        Harness.Equal(4, navigator.Entries.Count, "显示隐藏文件");
        Harness.Sequence(["b", ".hidden", "a.txt", "c.bin"], navigator.Entries.Select(x => x.Name), "目录优先 + 名称序");

        navigator.SetOptions(new SftpListingOptions(ShowHidden: true, Sort: SftpSortMode.Size, Descending: true));
        Harness.Sequence(["b", "c.bin", "a.txt", ".hidden"], navigator.Entries.Select(x => x.Name),
            "按大小倒序（目录仍在前）");

        navigator.SetOptions(new SftpListingOptions(Filter: "TXT"));
        Harness.Sequence(["a.txt"], navigator.Entries.Select(x => x.Name), "筛选大小写不敏感");
        Harness.Equal(1, navigator.VisibleCount, "VisibleCount 反映筛选结果");

        // 可逆性 1：清空筛选必须回到"未筛选"的全量，而不是停在筛选结果上再筛。
        navigator.SetOptions(new SftpListingOptions(ShowHidden: true, Filter: string.Empty));
        Harness.Equal(4, navigator.Entries.Count, "清空筛选恢复全量（entries 只能从 raw 投影）");
        Harness.Sequence(["b", ".hidden", "a.txt", "c.bin"], navigator.Entries.Select(x => x.Name),
            "清空后回到默认名称序（仍是原始集合）");

        // 可逆性 2：关掉"显示隐藏"后再打开，被隐藏的项目必须回来（不能永久丢弃）。
        navigator.SetOptions(new SftpListingOptions(ShowHidden: false));
        Harness.Sequence(["b", "a.txt", "c.bin"], navigator.Entries.Select(x => x.Name),
            "关闭显示隐藏后只剩 3 项");
        navigator.SetOptions(new SftpListingOptions(ShowHidden: true));
        Harness.Equal(4, navigator.Entries.Count, "重新打开显示隐藏恢复被隐藏的项目");

        // 可逆性 3：筛选收窄后再打开隐藏，命中数按原始集合计算。
        navigator.SetOptions(new SftpListingOptions(ShowHidden: false, Filter: "txt"));
        Harness.Sequence(["a.txt"], navigator.Entries.Select(x => x.Name), "隐藏 + 筛选叠加");
        navigator.SetOptions(new SftpListingOptions(ShowHidden: true, Filter: "hidden"));
        Harness.Sequence([".hidden"], navigator.Entries.Select(x => x.Name), "切换显示隐藏后筛选仍作用于全量");

        Harness.Equal(before, session.Listed.Count, "所有筛选/排序都没有再打远端");
    }

    /// <summary>家目录与 ~ / 相对路径（T7 会把 raw path 直接交给我们）。</summary>
    private static async Task HomeAndTildeAsync()
    {
        var session = new FakeFileSession("/home/u");
        using var navigator = new SftpDirectoryNavigator(new FakeSessions("tab-1", session), reporter: null);

        Harness.Check(await navigator.OpenAsync(CancellationToken.None).ConfigureAwait(false), "打开控制通道");
        Harness.Equal("/home/u", navigator.HomeDirectory, "HomeDirectory 来自 RemoteFiles.Home");

        await navigator.NavigateAsync("~", SftpNavigationOrigin.Terminal, CancellationToken.None).ConfigureAwait(false);
        Harness.Equal("/home/u", navigator.CurrentDirectory, "~ 展开为家目录");

        await navigator.NavigateAsync("~/logs", SftpNavigationOrigin.Terminal, CancellationToken.None).ConfigureAwait(false);
        Harness.Equal("/home/u/logs", navigator.CurrentDirectory, "~/x 展开");

        await navigator.NavigateAsync("../etc", SftpNavigationOrigin.Terminal, CancellationToken.None).ConfigureAwait(false);
        Harness.Equal("/home/etc", navigator.CurrentDirectory, "相对路径 + .. 折叠");

        Harness.Check(!await navigator.NavigateAsync("/a\tb", SftpNavigationOrigin.Terminal, CancellationToken.None)
            .ConfigureAwait(false), "含控制字符的路径被拒");
        Harness.Equal(SftpNavigationFailureKind.Rejected, navigator.LastFailure!.Kind, "路径不合法归为 Rejected");
    }

    /// <summary>控制通道只打开一次（每个标签一条，不随导航重复建立）。</summary>
    private static async Task LazyOpenOnceAsync()
    {
        var session = new FakeFileSession();
        var sessions = new FakeSessions("tab-1", session);
        using var navigator = new SftpDirectoryNavigator(sessions, reporter: null);

        await navigator.NavigateAsync("/a", SftpNavigationOrigin.Terminal, CancellationToken.None).ConfigureAwait(false);
        await navigator.NavigateAsync("/b", SftpNavigationOrigin.Terminal, CancellationToken.None).ConfigureAwait(false);
        await navigator.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, sessions.ControlOpens, "控制通道只打开一次");
        Harness.Equal(0, sessions.TransferOpens, "导航绝不打开传输通道");
    }

    /// <summary>终端未连接/凭据缺失：false + NotConnected，且不会抛到 UI。</summary>
    private static async Task NotConnectedMapsToFalseAsync()
    {
        var session = new FakeFileSession();
        var sessions = new FakeSessions("tab-1", session) { ControlError = new IOException("终端尚未连接，无法打开文件面板。") };
        using var navigator = new SftpDirectoryNavigator(sessions, reporter: null);

        Harness.Check(!await navigator.NavigateAsync("/x", SftpNavigationOrigin.Terminal, CancellationToken.None)
            .ConfigureAwait(false), "未连接时返回 false");
        Harness.Equal(SftpNavigationFailureKind.NotConnected, navigator.LastFailure!.Kind, "分类为 NotConnected");
        Harness.Check(navigator.HomeDirectory is null, "未连接时 HomeDirectory 未知");
    }

    /// <summary>多标签：两个标签各自的会话、各自的当前目录，互不影响。</summary>
    private static async Task MultiTabIsolationAsync()
    {
        var left = new FakeFileSession("/home/left");
        var right = new FakeFileSession("/home/right");
        var leftSessions = new FakeSessions("tab-left", left);
        var rightSessions = new FakeSessions("tab-right", right);
        using var leftNavigator = new SftpDirectoryNavigator(leftSessions, reporter: null);
        using var rightNavigator = new SftpDirectoryNavigator(rightSessions, reporter: null);

        await leftNavigator.NavigateAsync("~", SftpNavigationOrigin.Terminal, CancellationToken.None).ConfigureAwait(false);
        await rightNavigator.NavigateAsync("/srv/app", SftpNavigationOrigin.User, CancellationToken.None).ConfigureAwait(false);

        Harness.Equal("/home/left", leftNavigator.CurrentDirectory, "左标签独立目录");
        Harness.Equal("/srv/app", rightNavigator.CurrentDirectory, "右标签独立目录");
        Harness.Equal("/home/left", leftNavigator.HomeDirectory, "左标签独立家目录");
        Harness.Equal("/home/right", rightNavigator.HomeDirectory, "右标签独立家目录");
        Harness.NotEqual(leftSessions.Session, rightSessions.Session, "两个标签不是同一个 SFTP 实例");

        leftSessions.DropTransfer();
        leftNavigator.Dispose();
        Harness.Check(!left.Disposed, "导航器 Dispose 不关闭会话（所有权属于标签容器）");
        Harness.Check(await rightNavigator.NavigateAsync("/srv", SftpNavigationOrigin.User, CancellationToken.None)
            .ConfigureAwait(false), "右标签不受左标签释放影响");
    }
}
