using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Files;

/// <summary>一个终端标签在文件侧的端口（T5/T6 提供；本类不创建它们）。</summary>
internal sealed record TerminalTabSyncPorts(
    ITerminalDirectorySource Directories,
    ITerminalInputSignal Input,
    ITerminalCdSink Sink,
    string? LoginUser);

/// <summary>
/// 文件面板的组合根：**一个终端标签一套 SFTP 与一个 navigator**，并把它们挂到
/// T7 的 <see cref="SftpTerminalSyncCoordinator"/> 上。
/// <para>
/// 线程模型（评审阻断项）：<see cref="StartPump"/> 在后台线程持续调用 <see cref="PumpAsync"/>，
/// 而 UI 线程会同时 <see cref="Register"/> / <see cref="Activate"/> / <see cref="Close"/>。
/// 因此 <c>tabs</c> 的所有访问都在 <c>tabsGate</c> 内，且**锁内绝不 await、绝不触发订阅事件**
/// （订阅方会同步回读 <c>tabs</c>，锁内回调会自锁）。
/// </para>
/// <para>
/// 生命周期（**顺序不可交换**，这是"路由所有权在终端通道"的直接后果）：
/// <code>
/// 标签关闭：
///   host.Close(tabId)
///     → 从 tabs 摘除（锁内）
///     → coordinator.Detach(tabId)        // 先退订，避免关闭过程中再收到 cwd
///     → queue.AbortForDisconnect()       // 取消传输，释放暂存
///     → sessions.DropTransfer()          // 关传输 SFTP
///     → sessions.Dispose()               // 关控制 SFTP
///     → 终端通道 Dispose（T5，内含 SshRoute.Dispose）
/// </code>
/// 反序会让 <c>SshRoute.ProxyPassword</c> 先被置空（<c>SshTransport.cs:208-213</c>），
/// 之后任何 SFTP 握手都会以空密码失败。
/// </para>
/// </summary>
internal sealed class SftpTerminalFilesHost : IDisposable
{
    private readonly Dictionary<string, Tab> tabs = new(StringComparer.Ordinal);
    private readonly object tabsGate = new();
    private readonly SftpTerminalSyncCoordinator coordinator;
    private readonly ISftpSessionFactory factory;
    private readonly IFileStaging staging;
    private readonly ILocalPathPolicy pathPolicy;
    private readonly IFreeSpaceProbe space;
    private readonly ITransferKeepAlive? keepAlive;
    private readonly SftpStagingJanitor janitor;
    private string? activeTabId;
    private bool disposed;

    public SftpTerminalFilesHost(
        SshTransport transport,
        ISshCredentials credentials,
        IFileStaging staging,
        ILocalPathPolicy pathPolicy,
        IFreeSpaceProbe space,
        ITransferKeepAlive? keepAlive,
        Func<long>? clock = null)
    {
        coordinator = new SftpTerminalSyncCoordinator(clock);
        coordinator.StatusChanged += (tabId, status) =>
        {
            // 锁内只取对象，文案赋值在锁外（VM 会 Raise PropertyChanged）。
            Tab? tab;
            lock (tabsGate) tabs.TryGetValue(tabId, out tab);
            if (tab is not null) tab.ViewModel.StatusText = Describe(status);
        };
        factory = new SshSftpSessionFactory(transport, credentials);
        this.staging = staging;
        this.pathPolicy = pathPolicy;
        this.space = space;
        this.keepAlive = keepAlive;
        janitor = new SftpStagingJanitor(staging);
    }

    /// <summary>
    /// 注册一个已连接的终端标签。`~` 依赖各自的 <c>RemoteFiles.Home</c>，所以每标签一套。
    /// 本方法全程同步（无 await），因此可以在 <c>tabsGate</c> 内完成"查重 + 创建 + 加入"，
    /// 避免并发 Register 同一标签时创建两套 SFTP。
    /// </summary>
    public SftpFilesViewModel Register(
        string tabId,
        ServerProfile server,
        TerminalTabSyncPorts ports,
        Func<ITerminalSftpAnchor?> anchor,
        Func<string?> secret)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (tabsGate)
        {
            if (tabs.TryGetValue(tabId, out Tab? existing)) return existing.ViewModel;

            var sessions = new SftpTabSessions(
                tabId,
                factory,
                () => new SftpSessionRequest(server, secret()),
                anchor);
            var reporter = new CoordinatorNavigationReporter(coordinator);
            var navigator = new SftpDirectoryNavigator(sessions, reporter);
            var queue = new SftpTransferQueue(sessions, staging, space, pathPolicy, keepAlive);
            var viewModel = new SftpFilesViewModel(
                server,
                navigator,
                queue,
                new SftpTextDocumentService(sessions),
                new SftpFileOperations(sessions))
            {
                FollowChanged = (followTerminal, followFiles) =>
                    coordinator.SetFollow(tabId, followTerminal, followFiles),
            };

            // 绑定顺序：navigator/VM 已就绪 → 再 Attach，保证协同器读到的
            // HomeDirectory/CurrentDirectory 可用。
            coordinator.Attach(new TerminalSyncBinding(tabId, ports.Directories, ports.Input, ports.Sink, navigator,
                ports.LoginUser));

            tabs[tabId] = new Tab(sessions, navigator, queue, viewModel);
            return viewModel;
        }
    }

    /// <summary>切标签：协同器会把后台标签的待办导航丢弃，文件面板只跟随当前标签。</summary>
    public void Activate(string? tabId)
    {
        lock (tabsGate) activeTabId = tabId;
        // 锁外调用：协同器可能立刻触发 StatusChanged，回调会去 tabsGate 取名。
        coordinator.SetActive(tabId);
    }

    /// <summary>"安装目录上报 hook"按钮（T7 的 <c>InstallHookAsync</c>；门控在 T7 里）。</summary>
    public Task<CdInjection> InstallHookAsync(string tabId, CancellationToken token) =>
        coordinator.InstallHookAsync(tabId, token);

    /// <summary>
    /// 宿主循环（50–100 ms 一次；<see cref="StartPump"/>）。协同器与传输队列都**不内置计时器**，
    /// 因此"防抖""节流"在真机与单测里是同一套代码。
    /// </summary>
    public async Task PumpAsync(CancellationToken token)
    {
        await coordinator.PumpAsync(token).ConfigureAwait(false);

        Tab[] snapshot;
        lock (tabsGate) snapshot = tabs.Values.ToArray();
        foreach (Tab tab in snapshot)
            await tab.Queue.PumpAsync(token).ConfigureAwait(false);
    }

    public void StartPump(CancellationToken token) => _ = Task.Run(async () =>
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await PumpAsync(token).ConfigureAwait(false);
                await Task.Delay(80, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (error is IOException or InvalidOperationException) { /* 下一轮重试 */ }
        }
    }, token);

    /// <summary>
    /// App 生命周期钩子（iOS：切后台必须中止并提示；Android：首版同样中止，
    /// 前台服务保活留给 T10 的 <see cref="ITransferKeepAlive"/>）。
    /// </summary>
    public void OnBackground(bool background)
    {
        if (!background) return;
        _ = AbortTransfersForBackground();
    }

    /// <summary>T10：无条件中止所有标签的传输，返回被处理的任务数。</summary>
    public int AbortTransfersForBackground()
    {
        Tab[] snapshot;
        lock (tabsGate) snapshot = tabs.Values.ToArray();
        int touched = 0;
        foreach (Tab tab in snapshot) touched += tab.Queue.AbortForBackground();
        return touched;
    }

    /// <summary>T10：排队 + 传输中的任务总数（锁内快照、锁外查询队列避免嵌套锁）。</summary>
    public int PendingTransferCount
    {
        get
        {
            Tab[] snapshot;
            lock (tabsGate) snapshot = tabs.Values.ToArray();
            int total = 0;
            foreach (Tab tab in snapshot) total += tab.Queue.PendingCount;
            return total;
        }
    }

    /// <summary>冷启动清扫暂存残片（T3 的 OwnedName 文件 + Core 的 <c>.partial</c>）。</summary>
    public SftpStagingSweepResult Sweep() => janitor.Sweep(DateTimeOffset.UtcNow.AddHours(-24));

    public void Close(string tabId)
    {
        Tab? tab;
        string? remainingActive;
        lock (tabsGate)
        {
            if (!tabs.Remove(tabId, out tab)) return;
            if (string.Equals(activeTabId, tabId, StringComparison.Ordinal)) activeTabId = null;
            remainingActive = activeTabId;
        }

        // 全部在锁外：Detach / Dispose 可能触发协同器与队列的订阅回调。
        coordinator.Detach(tabId);
        tab.Queue.AbortForDisconnect();
        tab.Sessions.DropTransfer();
        tab.ViewModel.Dispose();
        tab.Sessions.Dispose();
        tab.Queue.Dispose();
        if (remainingActive is null) coordinator.SetActive(null);
    }

    private static string Describe(SftpCdStatus status) => status switch
    {
        SftpCdStatus.FollowingTerminal => "已跟随终端目录",
        SftpCdStatus.TerminalBusy => "终端忙碌，文件面板已独立切换",
        SftpCdStatus.NotConnected => "连接已断开",
        SftpCdStatus.Disabled => "联动已关闭",
        SftpCdStatus.InvalidPath => "路径不合法",
        SftpCdStatus.NavigationRejected => "目录不可达",
        _ => "导航失败",
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        string[] keys;
        lock (tabsGate) keys = tabs.Keys.ToArray();
        foreach (string tabId in keys) Close(tabId);
        coordinator.Dispose();
    }

    private sealed record Tab(
        SftpTabSessions Sessions,
        SftpDirectoryNavigator Navigator,
        SftpTransferQueue Queue,
        SftpFilesViewModel ViewModel);
}
