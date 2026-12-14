namespace ApexShell.Mobile.Security;

/// <summary>
/// 把 T5 的 <c>TerminalSessionController</c> 与 T6 的 <c>TerminalUiCommandRouter</c>
/// 适配成 T7 的三个极小接口。
/// <para>
/// 装配点（T6 <c>TerminalTabHost.EnsureRuntime</c>，<c>src/Mobile</c>）：
/// <code>
/// var sync = new TerminalSessionSyncAdapter(controller, router, MainThread.BeginInvokeOnMainThread);
/// coordinator.Attach(new TerminalSyncBinding(tabId, sync, sync, sync, t8Navigator, server.Username));
/// </code>
/// 退出时 <c>sync.Dispose()</c> + <c>coordinator.Detach(tabId)</c>（由 T6 的 <c>SyncDetach</c> 钩子驱动）。
/// </para>
/// <para>
/// 为什么需要它而不是让协同器直接吃具体类型：T7 的 <c>src/MobileSecurity/Sync</c> 必须能在
/// <c>net10.0</c> 测试工程里用 fake 驱动（无 WebView、无 SSH），所以协同器只依赖接口。
/// </para>
/// <para>
/// **线程**：三个事件都可能来自 WebView 桥线程（T5 §1.3 明确桥线程不保证主线程），
/// 而 <see cref="SftpTerminalSyncCoordinator"/> 约定在 UI 线程运行且无内部锁。
/// 因此本类把每个事件投递到注入的 <c>post</c>（组合根传 <c>MainThread.BeginInvokeOnMainThread</c>）；
/// 测试传同步执行并计数，断言"每个事件都经过封送"。
/// </para>
/// </summary>
public sealed class TerminalSessionSyncAdapter :
    ITerminalDirectorySource,
    ITerminalInputSignal,
    ITerminalCdSink,
    IDisposable
{
    private readonly TerminalSessionController controller;
    private readonly TerminalUiCommandRouter router;
    private readonly Action<Action> post;
    private readonly Action<string> working;
    private readonly Action<string, string> prompt;
    private readonly Action userInput;
    private int injecting;
    private bool disposed;

    public TerminalSessionSyncAdapter(
        TerminalSessionController controller,
        TerminalUiCommandRouter router,
        Action<Action>? post = null)
    {
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        this.router = router ?? throw new ArgumentNullException(nameof(router));
        // 默认同步执行：单测/无 UI 宿主时行为等价于"回调线程直接分发"。
        this.post = post ?? (static action => action());
        // 保存委托实例：Dispose 必须用同一个实例退订（否则 T5/T6 的事件里留下悬空引用）。
        working = path => this.post(() => WorkingDirectoryChanged?.Invoke(path));
        prompt = (user, path) => this.post(() => PromptPathChanged?.Invoke(user, path));
        userInput = OnUserInput;
        router.WorkingDirectoryChanged += working;
        router.PromptPathChanged += prompt;
        controller.UserInputSent += userInput;      // ← T5 增量（§3.4），只加不改
    }

    public event Action<string>? WorkingDirectoryChanged;
    public event Action<string, string>? PromptPathChanged;
    public event Action? UserInputSent;

    /// <summary>T5 的状态机是否处于 Connected（<c>TerminalSessionState</c>）。</summary>
    public bool Connected => controller.State == TerminalSessionState.Connected;

    /// <summary>
    /// 实时读取 alternate screen。T5 的 <c>Pump</c> 与 <c>History</c> 都是 public，
    /// <c>InAlternateScreen</c> 是 <c>TerminalHistoryBuffer</c> 的 public 属性
    /// （<c>T5-terminal-engine-plan.md</c> §1.7），因此**不需要**给 T5 再加属性。
    /// </summary>
    public bool InAlternateScreen => controller.Pump.History.InAlternateScreen;

    /// <summary>
    /// 写入一段文本。<b>本端注入不计入"用户输入"</b>：注入期间用计数器屏蔽
    /// <see cref="UserInputSent"/>，否则协同器会把自己刚发的 <c>cd</c> 当成用户按键，
    /// 清掉"等回显"标记，防回环就失效了。
    /// </summary>
    public async Task SendTextAsync(string text, CancellationToken token)
    {
        Interlocked.Increment(ref injecting);
        try { await controller.SendTextAsync(text, token).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref injecting); }
    }

    private void OnUserInput()
    {
        // T5 的 OnInput/SendTextAsync/SendControlAsync 都在同步段触发该事件（§3.4），
        // 因此注入期间的同步段能被可靠屏蔽。屏蔽判断必须在**桥线程**做：
        // 若先封送再判断，injecting 可能已经递减。
        if (Volatile.Read(ref injecting) > 0) return;
        post(() => UserInputSent?.Invoke());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        router.WorkingDirectoryChanged -= working;
        router.PromptPathChanged -= prompt;
        controller.UserInputSent -= userInput;
    }
}
