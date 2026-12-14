using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// T7 契约 <c>ISftpDirectoryNavigator</c>（<c>T7 §3.1</c>）的移动端实现：
/// 串行化导航、40 s 超时、本地筛选/排序，以及在导航成功后把结果回报给
/// <see cref="ISftpNavigationReporter"/>（生产实现转发到 T7 的
/// <c>SftpTerminalSyncCoordinator</c>）。
/// <para>
/// **它不做的事**（越界即错）：
/// <list type="bullet">
/// <item>不发 <c>cd</c>：注入由 T7 的协同器门控（atPrompt / alternate screen / 开关 / 单引号转义）。</item>
/// <item>不处理终端字节流：那是 T5。</item>
/// <item>不打开 SSH：由 <see cref="ISftpTabSessions"/> 经 <see cref="ISftpSessionFactory"/> 完成
///       （同 peer 校验见 <c>SshSftpSessionFactory</c>）。</item>
/// </list>
/// </para>
/// <para>
/// **原始列表单独保存**（<c>raw</c>）：<c>entries</c> 只是 <c>raw</c> 经过当前
/// <see cref="Options"/> 的投影。若把筛选结果当作"当前列表"再二次筛选，
/// 隐藏文件/被筛掉的项目一旦丢失就再也回不来（打开"显示隐藏"或清空筛选都无效）。
/// </para>
/// <para>
/// **串行化 + 防乱序**：<c>navGate</c> 保证同一时刻只有一次远端列表请求；
/// 排队期间若有更新的导航到达（用户连点两个目录，或终端那里两次 <c>cd</c>），
/// 早的那次在真正读远端**之前**发现自己是旧请求，直接返回（不再打一次往返），
/// 于是面板最终状态一定等于最后一次请求。**不取消正在进行的请求**：取消只来自
/// 调用方 token 或 40 s 超时，避免把"半应用的目录"写进状态。
/// </para>
/// </summary>
public sealed class SftpDirectoryNavigator : ISftpDirectoryNavigator, IDisposable
{
    /// <summary>与桌面 <c>SessionPane.Files.cs:171</c> 的 <c>CancelAfter(TimeSpan.FromSeconds(40))</c> 同口径。</summary>
    public const int DefaultTimeoutSeconds = 40;

    private readonly SemaphoreSlim navGate = new(1, 1);
    private readonly ISftpTabSessions sessions;
    private readonly ISftpNavigationReporter? reporter;
    private readonly TimeSpan timeout;
    private RemoteEntry[] entries = [];
    private RemoteEntry[] raw = [];
    private string? current;
    private string? home;
    private long navigations;
    private long latest;
    private int disposed;

    public SftpDirectoryNavigator(
        ISftpTabSessions sessions,
        ISftpNavigationReporter? reporter = null,
        TimeSpan? timeout = null)
    {
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        this.reporter = reporter;
        this.timeout = timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        if (this.timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    /// <summary>所属标签 id（必须与 T7 <c>TerminalSyncBinding.TabId</c> 一致）。</summary>
    public string TabId => sessions.TabId;

    /// <summary><c>ISftpDirectoryNavigator.CurrentDirectory</c>：<c>null</c> = SFTP 尚未就绪。</summary>
    public string? CurrentDirectory => current;

    /// <summary><c>ISftpDirectoryNavigator.HomeDirectory</c>：来自 <c>RemoteFiles.Home</c>，未知时 <c>null</c>。</summary>
    public string? HomeDirectory => home ?? sessions.Control?.Home;

    /// <summary>当前视图（已筛选/排序）。</summary>
    public IReadOnlyList<RemoteEntry> Entries => entries;

    /// <summary>已筛选后的项目数（状态栏 <c>n / m</c> 的 <c>n</c>）。</summary>
    public int VisibleCount => entries.Length;

    /// <summary>上一次列表的原始项目数（<c>m</c>）。</summary>
    public int TotalCount { get; private set; }

    /// <summary>筛选 / 排序 / 隐藏文件开关。</summary>
    public SftpListingOptions Options { get; private set; } = new();

    /// <summary>最近一次失败（成功后清空）。</summary>
    public SftpNavigationFailure? LastFailure { get; private set; }

    /// <summary>协同器回报失败时的错误文本（不影响目录状态）。</summary>
    public string? LastSyncError { get; private set; }

    /// <summary>真正发起过多少次远端列表请求（诊断 + 测试断言"不重复请求"）。</summary>
    public long NavigationCount => Interlocked.Read(ref navigations);

    /// <summary>目录状态变化（在调用线程上触发；MAUI 侧自行切主线程）。</summary>
    public event Action<SftpDirectoryView>? Changed;

    /// <summary>
    /// 打开控制通道（幂等）并缓存 <c>Home</c>。
    /// <c>false</c> = 终端未连接 / 凭据缺失（UI 显示"请先连接终端"）。
    /// </summary>
    public async Task<bool> OpenAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        try
        {
            ISftpFileSession session = await sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
            home = session.Home;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            RecordFailure(new SftpNavigationFailure(SftpNavigationFailureKind.NotConnected, error.Message));
            return false;
        }
    }

    /// <summary>
    /// <c>ISftpDirectoryNavigator.NavigateAsync</c>。
    /// <para>
    /// 返回值语义与 T7 的用法严格对齐（<c>T7 §3.2</c> 的 <c>NavigateAsync</c>）：
    /// <c>false</c> ⇒ <c>SftpCdStatus.NavigationRejected</c>（目录不可达 / 超时）；
    /// <c>true</c> ⇒ <c>SftpCdStatus.FollowingTerminal</c>。被更新请求取代的导航返回 <c>true</c>：
    /// 它没有把面板带到错误的地方，结果由取代它的那次导航回报，而 T7 读取的
    /// <see cref="CurrentDirectory"/> 始终是事实源。
    /// </para>
    /// </summary>
    public Task<bool> NavigateAsync(string absolutePath, SftpNavigationOrigin origin, CancellationToken token) =>
        NavigateCoreAsync(absolutePath, origin, report: true, token);

    /// <summary>刷新当前目录（下拉刷新 / 上传或文本保存完成后）。**不触发协同器回报**。</summary>
    public Task<bool> RefreshAsync(CancellationToken token)
    {
        string? target = current;
        if (target is not null) return NavigateCoreAsync(target, SftpNavigationOrigin.Terminal, report: false, token);

        return OpenThenHomeAsync(token);
    }

    private async Task<bool> OpenThenHomeAsync(CancellationToken token)
    {
        if (!await OpenAsync(token).ConfigureAwait(false)) return false;
        return await NavigateCoreAsync("~", SftpNavigationOrigin.Terminal, report: false, token).ConfigureAwait(false);
    }

    /// <summary>本地重新筛选/排序（不发 SFTP 请求）。</summary>
    public void SetOptions(SftpListingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        Reapply();
    }

    /// <summary>
    /// 用当前 <see cref="Options"/> 重排/重筛**原始列表**（零 I/O）。
    /// 必须从 <c>raw</c> 出发：对已筛选结果再筛选会让被隐藏/被过滤的项目永久丢失。
    /// </summary>
    public void Reapply()
    {
        entries = SftpDirectoryListing.Apply(raw, Options).Entries.ToArray();
        Raise();
    }

    private async Task<bool> NavigateCoreAsync(
        string absolutePath,
        SftpNavigationOrigin origin,
        bool report,
        CancellationToken token)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(absolutePath)) return false;

        long mine = Interlocked.Increment(ref latest);
        await navGate.WaitAsync(token).ConfigureAwait(false);
        bool applied = false;
        try
        {
            // 已被更新请求取代：不再打一次远端往返（"防乱序"的关键一行）。
            if (mine != Volatile.Read(ref latest)) return true;

            ISftpFileSession session;
            try
            {
                session = await sessions.GetControlAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                RecordFailure(new SftpNavigationFailure(SftpNavigationFailureKind.NotConnected, error.Message, absolutePath));
                return false;
            }
            home = session.Home;

            string cleaned;
            try
            {
                cleaned = SftpPathPolicy.ResolvePath(current ?? home, home, absolutePath);
            }
            catch (IOException error)
            {
                RecordFailure(new SftpNavigationFailure(SftpNavigationFailureKind.Rejected, error.Message, absolutePath));
                return false;
            }

            IReadOnlyList<RemoteEntry> listed;
            Interlocked.Increment(ref navigations);
            try
            {
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutSource.CancelAfter(timeout);
                listed = await session.ListAsync(cleaned, timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // 超时说明这条通道可能已经卡死（Core 的 OperationTimeout 是 60 s）：
                // 丢弃它，下次导航会经同一个 anchor 重开（指纹与路由不变）。
                sessions.DropControl();
                home = null;
                RecordFailure(new SftpNavigationFailure(SftpNavigationFailureKind.Timeout,
                    "读取目录超时，请刷新或重新连接 SFTP。", absolutePath));
                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                RecordFailure(new SftpNavigationFailure(SftpNavigationFailureKind.Rejected, error.Message, absolutePath));
                return false;
            }

            // 等远端的过程中可能有更新的请求排队：旧结果不得覆盖视图。
            if (mine != Volatile.Read(ref latest)) return true;

            bool rebound = !string.Equals(current, cleaned, StringComparison.Ordinal);
            current = cleaned;
            // 桌面换目录时会清空筛选框（SessionPane.Files.cs:188 ResetFileFilter）。
            if (rebound) Options = Options with { Filter = string.Empty };
            TotalCount = listed.Count;
            raw = listed.ToArray();
            entries = SftpDirectoryListing.Apply(raw, Options).Entries.ToArray();
            LastFailure = null;
            applied = true;
        }
        finally
        {
            navGate.Release();
        }

        Raise();
        // 回报必须在释放 navGate **之后**：OnUserDirectoryAsync 可能触发终端 cd，
        // 终端的 OSC 7 回显又会经协同器回到本对象（T7 §3.3 的闭环），持锁回报会自锁。
        if (applied && report) await ReportAsync(origin, token).ConfigureAwait(false);
        return true;
    }

    private void RecordFailure(SftpNavigationFailure failure)
    {
        LastFailure = failure;
        Raise();
    }

    private void Raise() => Changed?.Invoke(
        new SftpDirectoryView(current, HomeDirectory, entries, TotalCount, LastFailure));

    private async Task ReportAsync(SftpNavigationOrigin origin, CancellationToken token)
    {
        if (reporter is null) return;
        if (origin == SftpNavigationOrigin.Terminal)
        {
            // 只同步基准目录：绝不反向注入 cd（T7 的 OnTerminalDirectory 语义）。
            try { reporter.OnNavigatedByTerminal(TabId, current); }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            {
                LastSyncError = error.Message;
            }
            return;
        }

        if (current is null) return;
        try
        {
            await reporter.OnNavigatedByUserAsync(TabId, current, token).ConfigureAwait(false);
            LastSyncError = null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // 注入被拒绝不是导航失败：目录已经切了，只是终端没跟过去。
            LastSyncError = error.Message;
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        entries = [];
        raw = [];
        // 不 Dispose navGate：Dispose 与一次进行中的导航并发时，Release() 会抛
        // ObjectDisposedException 并盖掉真正的取消/超时异常。SemaphoreSlim 不持有
        // OS 句柄（未用 WaitHandle），不释放不会泄漏句柄。
    }
}
