namespace ApexShell.Mobile.Security;

/// <summary>一个终端标签与它自己的 SFTP 浏览面板的绑定。</summary>
/// <param name="TabId">T6 的标签 id（<c>TerminalTabChange.TabId</c>）。</param>
/// <param name="Directories">终端目录报告来源（T6 router 的适配）。</param>
/// <param name="Input">用户输入观察点（T5 controller 的适配）。</param>
/// <param name="Sink">终端写入通道（T5 controller 的适配）。</param>
/// <param name="Navigator">该标签的 SFTP 浏览面板（T8 实现）。</param>
/// <param name="LoginUser">该标签的登录用户；未知时传 <c>null</c>（等价桌面的"只接受绝对路径"分支）。</param>
public sealed record TerminalSyncBinding(
    string TabId,
    ITerminalDirectorySource Directories,
    ITerminalInputSignal Input,
    ITerminalCdSink Sink,
    ISftpDirectoryNavigator Navigator,
    string? LoginUser = null);

/// <summary>
/// 终端 ↔ SFTP 目录的双向协同器（T7 的主入口）。
/// <para>
/// 职责：
/// <list type="bullet">
/// <item>终端 → SFTP：<see cref="TerminalDirectoryTracker"/> 判定需要跟随后，经
///       <b>可注入时钟的防抖</b>合并连续 <c>cd</c>，再调
///       <see cref="ISftpDirectoryNavigator.NavigateAsync"/>(<see cref="SftpNavigationOrigin.Terminal"/>)；</item>
/// <item>SFTP → 终端：T8 在用户导航完成后调 <see cref="OnUserDirectoryAsync"/>，经
///       <c>atPrompt</c> + alternate screen 双重门控与 <see cref="PosixShellQuote"/> 转义，
///       发送 <c>" cd -- 'quoted'\r"</c>；</item>
/// <item>防回环：终端驱动的导航（<see cref="OnTerminalDirectory"/>）绝不反向注入 cd；
///       本端注入产生的回显按 <see cref="DirectoryReportDecision.EchoSuppressed"/> 消费；</item>
/// <item>多标签隔离：每标签独立 tracker + navigator，只有**当前激活标签**能驱动文件面板，
///       也只有它能被 SFTP 驱动注入。</item>
/// </list>
/// </para>
/// <para>
/// **不持有定时器**：生产侧由宿主（T8 的页面或 App 生命周期）每 50–100ms 调
/// <see cref="PumpAsync"/>；测试用假时钟精确控制到期时刻。这样"防抖"是可断言的，
/// 而不是靠 <c>Task.Delay</c> 猜时间。
/// </para>
/// <para>线程：本类不做内部锁，约定由宿主在 UI 线程调用（T6 的事件回调需自行切主线程）。</para>
/// </summary>
public sealed class SftpTerminalSyncCoordinator : IDisposable
{
    /// <summary>终端 → SFTP 的合并窗口。桌面没有它（靠 <c>fileAction</c> 串行拒绝并发导航），移动端加上以免 <c>cd a &amp;&amp; cd b</c> 连发两次 SFTP 列表请求。</summary>
    public const int DefaultDebounceMs = 120;

    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingNavigation> pending = new(StringComparer.Ordinal);
    private readonly List<string> due = new();
    private readonly Func<long> clock;
    private readonly int debounceMs;
    private string? activeTabId;
    private bool disposed;

    public SftpTerminalSyncCoordinator(Func<long>? clock = null, int debounceMs = DefaultDebounceMs)
    {
        if (debounceMs < 0 || debounceMs > 5000)
            throw new ArgumentOutOfRangeException(nameof(debounceMs), debounceMs, "防抖窗口必须在 0 到 5000ms 之间。");
        // 可注入时钟：测试要断言"120ms 内只导航一次"，不能依赖真实时间。
        this.clock = clock ?? (static () => Environment.TickCount64);
        this.debounceMs = debounceMs;
    }

    /// <summary>联动状态的 UI 回报（状态条）。在调用线程上触发，订阅方自行切 UI 线程。</summary>
    public event Action<string, SftpCdStatus>? StatusChanged;

    /// <summary>当前激活标签（<c>null</c> = 没有终端标签）。</summary>
    public string? ActiveTabId => activeTabId;

    /// <summary>待到期的导航数量（测试与诊断用）。</summary>
    public int PendingCount => pending.Count;

    /// <summary>绑定一个标签。重复绑定同一 <c>TabId</c> 会先 <see cref="Detach"/>。</summary>
    public TerminalDirectoryTracker Attach(TerminalSyncBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (string.IsNullOrEmpty(binding.TabId)) throw new ArgumentException("标签 id 不能为空。", nameof(binding));
        ArgumentNullException.ThrowIfNull(binding.Directories);
        ArgumentNullException.ThrowIfNull(binding.Input);
        ArgumentNullException.ThrowIfNull(binding.Sink);
        ArgumentNullException.ThrowIfNull(binding.Navigator);
        ThrowIfDisposed();

        Detach(binding.TabId);

        var tracker = new TerminalDirectoryTracker(binding.TabId);
        tracker.SetLoginUser(binding.LoginUser);
        tracker.SetHomeDirectory(binding.Navigator.HomeDirectory);
        tracker.SetCurrentDirectory(binding.Navigator.CurrentDirectory);
        tracker.SetConnected(binding.Sink.Connected);
        // 两个开关默认开启（桌面"跟随终端 + 自动路径"的默认联动）；关闭见 SetFollow。
        tracker.FollowTerminal = true;
        tracker.FollowFiles = true;

        Action<string> working = path => OnWorkingDirectory(binding.TabId, path);
        Action<string, string> prompt = (user, path) => OnPromptPath(binding.TabId, user, path);
        Action input = () => OnUserInput(binding.TabId);

        binding.Directories.WorkingDirectoryChanged += working;
        binding.Directories.PromptPathChanged += prompt;
        binding.Input.UserInputSent += input;

        sessions[binding.TabId] = new Session(tracker, binding, working, prompt, input);
        return tracker;
    }

    /// <summary>解绑并退订（必须用与 <see cref="Attach"/> 相同的委托实例，否则泄漏）。</summary>
    public void Detach(string tabId)
    {
        if (!sessions.TryGetValue(tabId, out Session? session)) return;
        sessions.Remove(tabId);
        pending.Remove(tabId);
        session.Binding.Directories.WorkingDirectoryChanged -= session.Working;
        session.Binding.Directories.PromptPathChanged -= session.Prompt;
        session.Binding.Input.UserInputSent -= session.Input;
        if (string.Equals(activeTabId, tabId, StringComparison.Ordinal)) activeTabId = null;
    }

    /// <summary>
    /// 切换激活标签。
    /// <para>
    /// **不串台的三条规则**：① 未到期的导航一律丢弃（后台标签的 <c>cd</c> 不能抢文件面板）；
    /// ② 其它标签的"等回显"标记清掉（它的回显属于旧标签的屏幕）；
    /// ③ 新激活标签用"最后一次已知终端目录"（或恢复现场保存的目录）重新对齐一次。
    /// </para>
    /// </summary>
    public void SetActive(string? tabId)
    {
        ThrowIfDisposed();
        activeTabId = tabId;
        pending.Clear();
        foreach (Session session in sessions.Values)
        {
            if (string.Equals(session.Tracker.TabId, tabId, StringComparison.Ordinal)) continue;
            session.Tracker.ClearPendingInjection();
        }
        if (tabId is null || !sessions.TryGetValue(tabId, out Session? active)) return;
        active.Tracker.SetConnected(active.Binding.Sink.Connected);
        active.Tracker.SetHomeDirectory(active.Binding.Navigator.HomeDirectory);
        active.Tracker.SetCurrentDirectory(active.Binding.Navigator.CurrentDirectory);
        if (!active.Tracker.FollowTerminal) return;
        string? target = active.Tracker.TakeRestoredDirectory() ?? active.Tracker.LastAbsoluteDirectory;
        if (target is null) return;
        Queue(active.Tracker.TabId, target, DirectoryReportKind.WorkingDirectory);
    }

    /// <summary>设置两个联动开关（桌面 <c>FollowPath</c> / <c>AutoPath</c> 的语义，但拆成独立开关）。</summary>
    public void SetFollow(string tabId, bool followTerminal, bool followFiles)
    {
        if (!sessions.TryGetValue(tabId, out Session? session)) return;
        session.Tracker.FollowTerminal = followTerminal;
        session.Tracker.FollowFiles = followFiles;
        if (!followFiles) session.Tracker.ClearPendingInjection();
        if (!followTerminal) pending.Remove(tabId);
    }

    public TerminalDirectoryTracker? GetTracker(string tabId) =>
        sessions.TryGetValue(tabId, out Session? session) ? session.Tracker : null;

    /// <summary>
    /// SFTP 面板要求"把终端切到这个目录"（用户在文件面板点了目录 / 上级 / 输入了路径）。
    /// 若门控拒绝，返回带原因的结果并在 <see cref="StatusChanged"/> 上回报。
    /// <para>
    /// 调用顺序（T8 实现方）：<c>await navigator.NavigateAsync(path, User, token)</c> 成功
    /// → 列表刷新完成 → <c>await coordinator.OnUserDirectoryAsync(tabId, path, token)</c>。
    /// 与桌面 <c>NavigateAsync</c> 末尾 <c>if (fromUser) SyncTerminalDirectory(cleaned)</c> 同一时机。
    /// </para>
    /// </summary>
    public Task<CdInjection> OnUserDirectoryAsync(string tabId, string? path, CancellationToken token)
    {
        ThrowIfDisposed();
        if (!sessions.TryGetValue(tabId, out Session? session))
            return Task.FromResult(new CdInjection(CdInjectionReason.NotConnected, string.Empty, path ?? string.Empty));

        if (string.IsNullOrEmpty(path))
        {
            StatusChanged?.Invoke(tabId, SftpCdStatus.InvalidPath);
            return Task.FromResult(new CdInjection(CdInjectionReason.InvalidPath, string.Empty, string.Empty));
        }
        string absolute = TerminalDirectoryTracker.Fold(path);
        if (!string.Equals(tabId, activeTabId, StringComparison.Ordinal))
        {
            // 非激活标签：只回报原因，绝不注入（防串台）。
            StatusChanged?.Invoke(tabId, SftpCdStatus.Disabled);
            return Task.FromResult(new CdInjection(CdInjectionReason.InactiveTab, string.Empty, absolute));
        }
        // 不在这里写 tracker.CurrentDirectory：InjectAsync 以 navigator 的当前目录为准（单一事实源）。
        return InjectAsync(tabId, session, absolute, token);
    }

    /// <summary>
    /// SFTP 的导航已经**由终端驱动**完成（T8 在 <c>NavigateAsync(Terminal)</c> 成功后调用）。
    /// 只同步基准目录并清掉待办，绝不反向注入 cd —— 这是防回环的第一道闸。
    /// </summary>
    public void OnTerminalDirectory(string tabId, string? path)
    {
        if (!sessions.TryGetValue(tabId, out Session? session)) return;
        session.Tracker.SetCurrentDirectory(TerminalDirectoryTracker.Fold(path ?? string.Empty));
        pending.Remove(tabId);
    }

    /// <summary>
    /// 直接注入一条 cd（不经过 SFTP 导航）。供"手动把终端切到面板目录"的按钮使用。
    /// 与 <see cref="OnUserDirectoryAsync"/> 共用同一门控与防回环记录。
    /// </summary>
    public Task<CdInjection> TryInjectAsync(string tabId, string? absolutePath, CancellationToken token)
    {
        ThrowIfDisposed();
        if (!sessions.TryGetValue(tabId, out Session? session))
            return Task.FromResult(new CdInjection(CdInjectionReason.NotConnected, string.Empty, absolutePath ?? string.Empty));
        if (!string.Equals(tabId, activeTabId, StringComparison.Ordinal))
        {
            StatusChanged?.Invoke(tabId, SftpCdStatus.Disabled);
            return Task.FromResult(new CdInjection(CdInjectionReason.InactiveTab, string.Empty, absolutePath ?? string.Empty));
        }
        return InjectAsync(tabId, session, absolutePath, token);
    }

    /// <summary>
    /// 安装/刷新 OSC 7 上报 hook（桌面"跟随终端"勾选时的 <c>InstallHook</c>）。
    /// 走 hook 专用门控（<see cref="TerminalDirectoryTracker.TryBuildHook"/>）：
    /// **允许 <c>Unknown</c>**（否则标准 bash/zsh 永远发不出第一条 OSC 7），
    /// 但<b>绝不</b>在 vim/top（alternate screen）或用户已在输入时打入脚本。
    /// 成功后把 <see cref="TerminalDirectoryTracker.HookInstalled"/> 置 true，
    /// 此后 <c>promptPath</c> 推断一律让位给 OSC 7，且再次调用只发 <c>" _sw_report_dir"</c>。
    /// </summary>
    public async Task<CdInjection> InstallHookAsync(string tabId, CancellationToken token)
    {
        ThrowIfDisposed();
        if (!sessions.TryGetValue(tabId, out Session? session))
            return new CdInjection(CdInjectionReason.NotConnected, string.Empty, string.Empty);

        TerminalDirectoryTracker tracker = session.Tracker;
        ITerminalCdSink sink = session.Binding.Sink;
        tracker.SetConnected(sink.Connected);

        CdInjection injection = tracker.TryBuildHook(sink.InAlternateScreen);
        if (!injection.Sent)
        {
            StatusChanged?.Invoke(tabId, MapReason(injection.Reason));
            return injection;
        }
        try
        {
            await sink.SendTextAsync(injection.Command, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            StatusChanged?.Invoke(tabId, SftpCdStatus.NotConnected);
            return injection with { Reason = CdInjectionReason.NotConnected };
        }
        tracker.HookInstalled = true;
        // hook 本身不改目录：不设 pendingInjectionTarget（否则会误吞紧随其后的第一条 OSC 7）。
        tracker.Gate.MarkInjectionSent();
        return injection;
    }

    /// <summary>推进防抖队列。宿主每 50–100ms 调一次；返回本次真正发起的导航数。</summary>
    public async Task<int> PumpAsync(CancellationToken token)
    {
        ThrowIfDisposed();
        if (pending.Count == 0) return 0;

        long now = clock();
        due.Clear();
        foreach (KeyValuePair<string, PendingNavigation> entry in pending)
        {
            if (now >= entry.Value.DueAt) due.Add(entry.Key);
        }
        if (due.Count == 0) return 0;

        int started = 0;
        foreach (string tabId in due)
        {
            PendingNavigation navigation = pending[tabId];
            pending.Remove(tabId);
            // 后台标签的到期任务直接丢弃：文件面板只跟随当前标签（§2 的多标签隔离）。
            if (!string.Equals(tabId, activeTabId, StringComparison.Ordinal)) continue;
            if (!sessions.TryGetValue(tabId, out Session? session)) continue;
            started++;
            await NavigateAsync(tabId, session, navigation.Path, token).ConfigureAwait(false);
        }
        return started;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (string tabId in new List<string>(sessions.Keys)) Detach(tabId);
        pending.Clear();
        due.Clear();
        activeTabId = null;
    }

    // ── 内部 ────────────────────────────────────────────────────────────────

    private async Task<CdInjection> InjectAsync(string tabId, Session session, string? absolutePath, CancellationToken token)
    {
        TerminalDirectoryTracker tracker = session.Tracker;
        ITerminalCdSink sink = session.Binding.Sink;
        // 每次注入前刷新事实（连接态、家目录、SFTP 当前目录），避免用陈旧快照做门控决策。
        tracker.SetConnected(sink.Connected);
        tracker.SetHomeDirectory(session.Binding.Navigator.HomeDirectory);
        tracker.SetCurrentDirectory(session.Binding.Navigator.CurrentDirectory);

        CdInjection injection = tracker.TryBuildCd(absolutePath, sink.InAlternateScreen);
        if (!injection.Sent)
        {
            StatusChanged?.Invoke(tabId, MapReason(injection.Reason));
            return injection;
        }
        try
        {
            await sink.SendTextAsync(injection.Command, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            // 发送通道在连接断开时抛 IO 异常：门控已经因为用户意图而转忙，等下一次 OSC 7 恢复。
            StatusChanged?.Invoke(tabId, SftpCdStatus.NotConnected);
            return injection with { Reason = CdInjectionReason.NotConnected };
        }
        tracker.ConfirmInjection(injection);
        // 同一目的地的待办导航取消，避免"先 cd 再被终端报告反过来导航一次"。
        pending.Remove(tabId);
        return injection;
    }

    private void OnWorkingDirectory(string tabId, string path)
    {
        if (!sessions.TryGetValue(tabId, out Session? session)) return;
        TerminalDirectoryTracker tracker = session.Tracker;
        tracker.SetConnected(session.Binding.Sink.Connected);
        OnReport(tabId, tracker.ReportWorkingDirectory(path));
    }

    private void OnPromptPath(string tabId, string user, string path)
    {
        if (!sessions.TryGetValue(tabId, out Session? session)) return;
        TerminalDirectoryTracker tracker = session.Tracker;
        tracker.SetConnected(session.Binding.Sink.Connected);
        OnReport(tabId, tracker.ReportPromptPath(user, path));
    }

    private void OnReport(string tabId, DirectoryReport report)
    {
        if (report.ShouldNavigate)
        {
            Queue(tabId, report.AbsolutePath!, report.Kind);
            return;
        }
        if (report.Decision == DirectoryReportDecision.EchoSuppressed &&
            string.Equals(tabId, activeTabId, StringComparison.Ordinal))
        {
            // 回显抑制：SFTP 本来就在目标目录，什么都不做（不导航、不提示"忙碌"）。
            StatusChanged?.Invoke(tabId, SftpCdStatus.FollowingTerminal);
        }
    }

    private void OnUserInput(string tabId)
    {
        if (!sessions.TryGetValue(tabId, out Session? session)) return;
        // 只关"注入门控"与"等回显"，**不**清"终端 → SFTP"的待办导航：
        // 用户回到终端输入，正是目录即将变化的信号，丢掉这条待办会漏掉一次跟随（桌面同）。
        session.Tracker.OnUserInput();
    }

    private void Queue(string tabId, string absolutePath, DirectoryReportKind kind)
    {
        // 非激活标签：tracker 的 last 已更新，但不排队（切回时由 SetActive 重新对齐）。
        if (!string.Equals(tabId, activeTabId, StringComparison.Ordinal)) return;
        pending[tabId] = new PendingNavigation(absolutePath, clock() + debounceMs, kind);
    }

    private async Task NavigateAsync(string tabId, Session session, string path, CancellationToken token)
    {
        ISftpDirectoryNavigator navigator = session.Binding.Navigator;
        try
        {
            bool moved = await navigator.NavigateAsync(path, SftpNavigationOrigin.Terminal, token).ConfigureAwait(false);
            if (!moved)
            {
                StatusChanged?.Invoke(tabId, SftpCdStatus.NavigationRejected);
                return;
            }
            session.Tracker.SetCurrentDirectory(navigator.CurrentDirectory);
            StatusChanged?.Invoke(tabId, SftpCdStatus.FollowingTerminal);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            StatusChanged?.Invoke(tabId, SftpCdStatus.NavigationFailed);
        }
    }

    private static SftpCdStatus MapReason(CdInjectionReason reason)
    {
        switch (reason)
        {
            case CdInjectionReason.NotConnected: return SftpCdStatus.NotConnected;
            case CdInjectionReason.FollowDisabled: return SftpCdStatus.Disabled;
            case CdInjectionReason.InactiveTab: return SftpCdStatus.Disabled;
            case CdInjectionReason.InvalidPath: return SftpCdStatus.InvalidPath;
            case CdInjectionReason.Unquotable: return SftpCdStatus.InvalidPath;
            case CdInjectionReason.NotAtPrompt: return SftpCdStatus.TerminalBusy;
            case CdInjectionReason.AlternateScreen: return SftpCdStatus.TerminalBusy;
            default: return SftpCdStatus.FollowingTerminal;
        }
    }

    private void ThrowIfDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(SftpTerminalSyncCoordinator));
    }

    private readonly record struct PendingNavigation(string Path, long DueAt, DirectoryReportKind Kind);

    private sealed class Session
    {
        internal Session(
            TerminalDirectoryTracker tracker,
            TerminalSyncBinding binding,
            Action<string> working,
            Action<string, string> prompt,
            Action input)
        {
            Tracker = tracker;
            Binding = binding;
            Working = working;
            Prompt = prompt;
            Input = input;
        }

        internal TerminalDirectoryTracker Tracker { get; }
        internal TerminalSyncBinding Binding { get; }
        internal Action<string> Working { get; }
        internal Action<string, string> Prompt { get; }
        internal Action Input { get; }
    }
}
