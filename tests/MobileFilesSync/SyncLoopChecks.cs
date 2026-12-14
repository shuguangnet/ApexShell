using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.FilesSyncChecks;

/// <summary>
/// **闭环**用例：真实的 T8 <see cref="SftpDirectoryNavigator"/> + 真实的 T7
/// <see cref="SftpTerminalSyncCoordinator"/>。
/// <para>
/// 这个工程（<c>tests/MobileFilesSync</c>）只在 T7 落地后才加入；它证明两件事：
/// <list type="number">
/// <item>终端切目录 → 文件面板跟随（<c>NavigateAsync(Terminal)</c>），且**绝不**反向注入 <c>cd</c>；</item>
/// <item>用户点目录 → <c>OnUserDirectoryAsync</c> → 终端收到 <c>" cd -- '…'\r"</c>，回显被抑制不再二次导航。</item>
/// </list>
/// </para>
/// </summary>
internal static class SyncLoopChecks
{
    internal static async Task RunAsync()
    {
        await TerminalDrivesFilesWithoutCdAsync().ConfigureAwait(false);
        await UserDrivesTerminalOnceAsync().ConfigureAwait(false);
        await FollowSwitchesGateInjectionAsync().ConfigureAwait(false);
        await InactiveTabNeverInjectsAsync().ConfigureAwait(false);
        await InstallHookGoesThroughCoordinatorAsync().ConfigureAwait(false);
        Harness.Pass("T7 协同器闭环");
    }

    private static (SftpTerminalSyncCoordinator Coordinator, SftpDirectoryNavigator Navigator, FakeCdSink Sink,
        FakeDirectorySource Directories, FakeInputSignal Input, TabFileSession Session, FakeClock Clock) NewFixture()
    {
        var clock = new FakeClock();
        var coordinator = new SftpTerminalSyncCoordinator(clock.Read);
        var session = new TabFileSession();
        var sessions = new TabSessions("tab-1", session);
        var navigator = new SftpDirectoryNavigator(sessions, new CoordinatorReporter(coordinator));
        var directories = new FakeDirectorySource();
        var input = new FakeInputSignal();
        var sink = new FakeCdSink();

        coordinator.Attach(new TerminalSyncBinding("tab-1", directories, input, sink, navigator, LoginUser: "u"));
        coordinator.SetActive("tab-1");
        return (coordinator, navigator, sink, directories, input, session, clock);
    }

    private static async Task TerminalDrivesFilesWithoutCdAsync()
    {
        var fixture = NewFixture();
        fixture.Directories.Cwd("/var/log");
        // T7 的防抖用可注入时钟：推进到窗口之后再由宿主泵一次（不依赖真实时间）。
        fixture.Clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs + 10);
        await fixture.Coordinator.PumpAsync(CancellationToken.None).ConfigureAwait(false);

        Harness.Sequence(["/var/log"], fixture.Session.Listed, "终端 cwd 驱动文件面板导航");
        Harness.Equal("/var/log", fixture.Navigator.CurrentDirectory, "面板目录跟随终端");
        Harness.Equal(0, fixture.Sink.Sent.Count, "终端驱动的导航绝不反向注入 cd（防回环第一道闸）");
        fixture.Coordinator.Dispose();
    }

    private static async Task UserDrivesTerminalOnceAsync()
    {
        var fixture = NewFixture();
        // 先让 tracker 进入 AtPrompt（一次可信的 OSC 7 报告），否则注入会被门控拒绝。
        fixture.Directories.Cwd("/home/u");
        fixture.Clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs + 10);
        await fixture.Coordinator.PumpAsync(CancellationToken.None).ConfigureAwait(false);
        int navigationsBefore = fixture.Session.Listed.Count;

        Harness.Check(await fixture.Navigator
            .NavigateAsync("/etc", SftpNavigationOrigin.User, CancellationToken.None).ConfigureAwait(false),
            "用户导航成功");
        Harness.Sequence([" cd -- '/etc'\r"], fixture.Sink.Sent, "用户导航触发一条 cd（单引号转义）");
        Harness.Equal(navigationsBefore + 1, fixture.Session.Listed.Count, "只多一次列表请求");

        // 回显：终端随后报告同一路径，必须被抑制（不再导航、不再注入）。
        fixture.Directories.Cwd("/etc");
        fixture.Clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs + 10);
        await fixture.Coordinator.PumpAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(navigationsBefore + 1, fixture.Session.Listed.Count, "回显不再触发第二次导航");
        Harness.Equal(1, fixture.Sink.Sent.Count, "回显不再注入第二条 cd");
        fixture.Coordinator.Dispose();
    }

    private static async Task FollowSwitchesGateInjectionAsync()
    {
        var fixture = NewFixture();
        fixture.Directories.Cwd("/home/u");
        fixture.Clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs + 10);
        await fixture.Coordinator.PumpAsync(CancellationToken.None).ConfigureAwait(false);

        fixture.Coordinator.SetFollow("tab-1", followTerminal: true, followFiles: false);
        await fixture.Navigator.NavigateAsync("/srv", SftpNavigationOrigin.User, CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Equal(0, fixture.Sink.Sent.Count, "FollowFiles 关闭时绝不注入");

        fixture.Coordinator.SetFollow("tab-1", followTerminal: false, followFiles: true);
        fixture.Directories.Cwd("/opt");
        fixture.Clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs + 10);
        await fixture.Coordinator.PumpAsync(CancellationToken.None).ConfigureAwait(false);
        Harness.Check(!fixture.Session.Listed.Contains("/opt"), "FollowTerminal 关闭时面板不跟随");
        fixture.Coordinator.Dispose();
    }

    private static async Task InactiveTabNeverInjectsAsync()
    {
        var fixture = NewFixture();
        fixture.Directories.Cwd("/home/u");
        fixture.Clock.Advance(SftpTerminalSyncCoordinator.DefaultDebounceMs + 10);
        await fixture.Coordinator.PumpAsync(CancellationToken.None).ConfigureAwait(false);

        fixture.Coordinator.SetActive("tab-other");
        await fixture.Navigator.NavigateAsync("/etc", SftpNavigationOrigin.User, CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Equal(0, fixture.Sink.Sent.Count, "非激活标签绝不跨标签注入（防串台）");
        fixture.Coordinator.Dispose();
    }

    private static async Task InstallHookGoesThroughCoordinatorAsync()
    {
        var fixture = NewFixture();
        CdInjection injection = await fixture.Coordinator.InstallHookAsync("tab-1", CancellationToken.None)
            .ConfigureAwait(false);
        Harness.Check(injection.Sent, "未知门控下允许安装 hook（否则标准 bash/zsh 永远发不出第一条 OSC 7）");
        Harness.Check(fixture.Sink.Sent.Count == 1 && fixture.Sink.Sent[0].Contains("_sw_report_dir", StringComparison.Ordinal),
            "注入的是 T7 的 OSC 7 脚本");
        fixture.Coordinator.Dispose();
    }

    /// <summary>T7 的 <c>OnUserDirectoryAsync</c> / <c>OnTerminalDirectory</c> 适配器（与生产实现同形）。</summary>
    private sealed class CoordinatorReporter(SftpTerminalSyncCoordinator coordinator) : ISftpNavigationReporter
    {
        public async Task OnNavigatedByUserAsync(string tabId, string path, CancellationToken cancellationToken) =>
            _ = await coordinator.OnUserDirectoryAsync(tabId, path, cancellationToken).ConfigureAwait(false);

        public void OnNavigatedByTerminal(string tabId, string? path) =>
            coordinator.OnTerminalDirectory(tabId, path);
    }
}

/// <summary>可手动推进的时钟（T7 的防抖必须可断言）。</summary>
internal sealed class FakeClock
{
    internal long Now { get; set; }

    internal long Read() => Now;
}

/// <summary>极简 SFTP 通道替身（只实现本组用例用到的成员）。</summary>
internal sealed class TabFileSession : ISftpFileSession
{
    public string Home { get; } = "/home/u";

    public List<string> Listed { get; } = [];

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken)
    {
        Listed.Add(path);
        return Task.FromResult<IReadOnlyList<RemoteEntry>>([]);
    }

    public Task<IReadOnlyList<TransferPlan>> PlanAsync(bool upload, string local, string remote,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task TransferAsync(TransferPlan plan, IProgress<long>? progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task DiscardPartialAsync(TransferPlan plan, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task CreateEmptyAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RenameAsync(string current, string updated, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task RemoveAsync(string path, bool directory, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task SetModeAsync(string path, string digits, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<RemoteDocument> OpenTextAsync(string path, string fallback, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<RemoteDocument> SaveTextAsync(RemoteDocument document, string text, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public void Dispose() { }
}

internal sealed class TabSessions(string tabId, ISftpFileSession session) : ISftpTabSessions
{
    public string TabId { get; } = tabId;

    public ISftpFileSession? Control { get; private set; }

    public ISftpFileSession? Transfer => Control;

    public bool IsOpen => Control is not null;

    public Task<ISftpFileSession> GetControlAsync(CancellationToken cancellationToken)
    {
        Control ??= session;
        return Task.FromResult(Control);
    }

    public Task<ISftpFileSession> EnsureTransferAsync(CancellationToken cancellationToken) =>
        GetControlAsync(cancellationToken);

    public void DropTransfer() { }

    public void DropControl() => Control = null;
}
