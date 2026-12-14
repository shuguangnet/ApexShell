// src/MobileSecurity/Resilience/AppLifecycleCoordinator.cs（新增）
namespace ApexShell.Mobile.Security.Resilience;

public enum AppLifecyclePhase
{
    Foreground = 0,
    Background = 1,
}

/// <summary>生命周期快照（锁外发布，UI 可安全读）。</summary>
public readonly record struct AppLifecycleSnapshot(
    AppLifecyclePhase Phase,
    bool ScreenOn,
    MemoryPressureLevel Pressure,
    bool MeteredNetwork,
    long ChangedAtTick)
{
    public static AppLifecycleSnapshot Initial { get; } = new(AppLifecyclePhase.Foreground, true, MemoryPressureLevel.Normal, false, 0);
}

/// <summary>主线程封送（生产实现：<c>MainThread.IsMainThread</c> / <c>MainThread.BeginInvokeOnMainThread</c>）。</summary>
public interface IUiDispatcher
{
    bool IsMainThread { get; }

    void Post(Action action);

    /// <summary>
    /// 在 UI 线程执行并**等待完成**（内部 await，不阻塞 UI）。
    /// <para>
    /// 用于两类必须在 UI 线程做的事（评审阻断项 3）：
    /// (1) 读 T6 的 <c>runtimes</c>/<c>servers</c> 无锁字典；
    /// (2) 触发 T5 的 <c>ConnectAsync</c>（它内部会 <c>slot.View?.Attach</c>、ShowNotice 等触碰视图）。
    /// </para>
    /// <para>生产实现：<c>MainThread.InvokeOnMainThreadAsync(work)</c>（已在 UI 线程时直接执行）。</para>
    /// </summary>
    Task InvokeAsync(Func<Task> work);
}

/// <summary>终端侧端口（生产实现：T6 的 <c>TerminalTabHost</c> 适配器，§2.10）。</summary>
public interface ITerminalLifecyclePort
{
    Task SuspendAllAsync(CancellationToken cancellationToken);

    Task ResumeActiveAsync(CancellationToken cancellationToken);

    /// <summary>驱逐一个标签的 WebView（T6 的 <c>EvictViewAsync</c>，§4.3 增量）。</summary>
    void EvictView(string tabId);

    /// <summary>把某个标签的历史缓冲收缩到 <paramref name="targetBytes"/>（T5 的 <c>TrimTo</c>，§4.2 增量）。</summary>
    void TrimHistory(string tabId, int targetBytes);
}

/// <summary>监控侧端口（生产实现转发到 T9 的 <c>MonitorHost</c>，§2.10）。</summary>
public interface IMonitorLifecyclePort
{
    void SetForeground(bool foreground);
    void SetScreenOn(bool screenOn);
    void SetMeteredNetwork(bool metered);
}

/// <summary>SFTP 侧端口（生产实现转发到 T8 的 <c>SftpTerminalFilesHost</c> + 队列，§2.10）。</summary>
public interface ISftpLifecyclePort
{
    /// <summary>= <c>ITransferKeepAlive.Supported</c>（Android 前台服务真实现时为 true）。</summary>
    bool KeepAliveSupported { get; }

    /// <summary>是否有排队/传输中的任务（= <c>PendingTransferCount &gt; 0</c>）。</summary>
    bool IsTransferring { get; }

    /// <summary>中止并清理暂存（T8 的 <c>AbortTransfersForBackground</c>，返回被处理任务数）。</summary>
    int AbortForBackground();

    /// <summary>iOS 短时收尾：刷在途字节、清理 <c>.partial</c>/暂存（在 <c>IBackgroundGuard</c> 窗口内执行）。</summary>
    Task FlushAndCleanupAsync(CancellationToken cancellationToken);
}

/// <summary>凭据边界（T3 的"不缓存明文 + 后台释放会话级引用"）。</summary>
public interface ICredentialBoundary
{
    /// <summary>
    /// 该标签现在能否不弹框重连（= 已保存凭据存在，或密钥库托管私钥可用）。
    /// 实现方**不得**在这里解密后缓存明文。
    /// </summary>
    bool CanReconnectWithoutPrompt(string tabId);

    /// <summary>释放所有会话级明文引用（不删除磁盘凭据、不碰 PortableVault）。</summary>
    void ClearInMemorySecrets();
}

/// <summary>
/// 重连闸门（生产实现转发到 <see cref="SessionReconnectCoordinator"/>）。
/// <para>
/// 契约（评审阻断项 2）：<see cref="SuspendForBackground"/> 只处理"待恢复重连"的标签，
/// <b>不得</b>停掉仍然连接的会话；<see cref="ResumeFromForeground"/> 必须先判断
/// "会话是否仍然活着"（活会话 → 只清状态，不重连、不要求凭据）。
/// </para>
/// <para>两个方法都要求调用方在 UI 线程（生产实现自带封送兜底）。</para>
/// </summary>
public interface ISshReconnectGate
{
    void SuspendForBackground();

    /// <param name="canReconnectWithoutPrompt">该标签能否不弹框重连（读已保存凭据/托管私钥）。</param>
    void ResumeFromForeground(Func<string, bool> canReconnectWithoutPrompt);
}

/// <summary>
/// App 生命周期编排器：前台/后台 × 亮屏/熄屏 × 内存压力 × 网络类型的唯一入口。
/// <para>
/// 它**只做编排**：所有副作用都经端口出去，因此 <c>tests/MobileResilience</c> 可以用
/// 记录型替身断言"顺序与分支"（§3.8），不需要 MAUI/Android/iOS。
/// </para>
/// <para>
/// 线程模型：状态在 <c>gate</c> 内；<c>await</c> 全部在锁外；<c>Changed</c>/<c>MemoryPlanIssued</c>
/// 在锁外触发；需要碰 UI 的驱逐动作经 <see cref="IUiDispatcher"/>。
/// </para>
/// </summary>
public sealed class AppLifecycleCoordinator
{
    private readonly ITerminalLifecyclePort terminal;
    private readonly IMonitorLifecyclePort monitor;
    private readonly ISftpLifecyclePort sftp;
    private readonly ICredentialBoundary credentials;
    private readonly ISshReconnectGate reconnect;
    private readonly IUiDispatcher ui;
    private readonly MemoryPressurePolicy memoryPolicy;
    private readonly Func<long> tick;
    private readonly object gate = new();

    private AppLifecyclePhase phase = AppLifecyclePhase.Foreground;
    private bool screenOn = true;
    private MemoryPressureLevel pressure = MemoryPressureLevel.Normal;
    private bool metered;
    private int entering;

    public AppLifecycleCoordinator(
        ITerminalLifecyclePort terminal,
        IMonitorLifecyclePort monitor,
        ISftpLifecyclePort sftp,
        ICredentialBoundary credentials,
        ISshReconnectGate reconnect,
        IUiDispatcher ui,
        MemoryPressurePolicy? memoryPolicy = null,
        Func<long>? tick = null)
    {
        this.terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        this.monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        this.sftp = sftp ?? throw new ArgumentNullException(nameof(sftp));
        this.credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        this.reconnect = reconnect ?? throw new ArgumentNullException(nameof(reconnect));
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
        this.memoryPolicy = memoryPolicy ?? new MemoryPressurePolicy();
        this.tick = tick ?? static () => Environment.TickCount64;
    }

    public event Action<AppLifecycleSnapshot>? Changed;

    public event Action<MemoryPressureDecision>? MemoryPlanIssued;

    public bool IsForeground { get { lock (gate) return phase == AppLifecyclePhase.Foreground; } }

    public bool IsScreenOn { get { lock (gate) return screenOn; } }

    public MemoryPressureLevel Pressure { get { lock (gate) return pressure; } }

    public AppLifecycleSnapshot Snapshot { get { lock (gate) return SnapshotLocked(); } }

    private AppLifecycleSnapshot SnapshotLocked() => new(phase, screenOn, pressure, metered, tick());

    /// <summary>
    /// 进入后台。**幂等**：重复调用（`Window.Stopped` + `Application.OnSleep` 双路）只执行一次。
    /// </summary>
    public async Task EnterBackgroundAsync(CancellationToken cancellationToken)
    {
        BackgroundPlan plan;
        lock (gate)
        {
            if (phase == AppLifecyclePhase.Background || entering != 0) return;
            entering = 1;
            phase = AppLifecyclePhase.Background;
            plan = LifecyclePlanner.PlanBackground(sftp.KeepAliveSupported, sftp.IsTransferring);
        }

        try
        {
            Publish();
            // 1) 监控先停：T9 的 SetForeground(false) 会 Stop 计时器，并让引擎在下一轮取消在途请求。
            if (plan.StopMonitor) monitor.SetForeground(false);

            // 2) 终端停推流（T6 的 OnSleepAsync：只记历史，不碰 WebView）。
            if (plan.SuspendTerminals) await terminal.SuspendAllAsync(cancellationToken).ConfigureAwait(false);

            // 3) SFTP：有前台服务就保持；否则中止 + 在短时窗口内清暂存。
            if (!plan.KeepTransfers)
            {
                if (plan.AbortTransfers) sftp.AbortForBackground();
                if (plan.FlushTransfers) await sftp.FlushAndCleanupAsync(cancellationToken).ConfigureAwait(false);
            }

            // 4) 释放会话级明文（不删磁盘凭据；T3 §2.7 下次 Read 重新解密）。
            if (plan.ClearInMemoryCredentials) credentials.ClearInMemorySecrets();

            // 5) 后台不自动重连：避免锁屏后每 30s 拨号一次。
            //    闸门实现会读 T6 的无锁字典（标签列表）→ 必须 UI 线程（评审阻断项 3）。
            if (plan.SuspendReconnect) RunOnUi(reconnect.SuspendForBackground);
        }
        finally
        {
            lock (gate) entering = 0;
        }
    }

    /// <summary>回到前台。幂等。</summary>
    public async Task EnterForegroundAsync(CancellationToken cancellationToken)
    {
        ForegroundPlan plan;
        lock (gate)
        {
            if (phase == AppLifecyclePhase.Foreground) return;
            phase = AppLifecyclePhase.Foreground;
            plan = LifecyclePlanner.PlanForeground(credentialAvailable: false);
        }

        Publish();
        if (plan.ResumeMonitor)
        {
            monitor.SetScreenOn(IsScreenOn);
            monitor.SetForeground(true);
            monitor.SetMeteredNetwork(IsMetered());
        }
        if (plan.ResumeTerminals) await terminal.ResumeActiveAsync(cancellationToken).ConfigureAwait(false);

        // 闸门实现会读 T6 的无锁字典与 T5 的 State → 必须 UI 线程（评审阻断项 3）。
        // 用 Func 包一层，避免在后台线程直接调用。
        RunOnUi(() => reconnect.ResumeFromForeground(credentials.CanReconnectWithoutPrompt));
    }

    /// <summary>
    /// 需要 UI 线程的动作统一走这里。用 <see cref="IUiDispatcher.Post"/>（fire-and-forget）而不是
    /// <c>InvokeAsync</c>：生命周期编排不能在 UI 线程上同步等一个"可能触发网络"的回调。
    /// </summary>
    private void RunOnUi(Action action)
    {
        if (ui.IsMainThread) action();
        else ui.Post(action);
    }

    /// <summary>亮屏/熄屏（Android 屏幕广播、iOS 前后台近似；平台差异见 §5.5）。</summary>
    public void SetScreenOn(bool value)
    {
        bool changed;
        lock (gate)
        {
            changed = screenOn != value;
            screenOn = value;
        }
        if (!changed) return;
        monitor.SetScreenOn(value);
        Publish();
    }

    /// <summary>网络快照（生产由 §2.7 的 <c>MauiNetworkMonitor</c> 驱动）。</summary>
    public void SetNetwork(NetworkStateSnapshot snapshot)
    {
        bool nextMetered = snapshot.Online && snapshot.Metered;
        bool changed;
        lock (gate)
        {
            changed = metered != nextMetered;
            metered = nextMetered;
        }
        if (!changed) return;
        monitor.SetMeteredNetwork(nextMetered);
        Publish();
    }

    /// <summary>
    /// 处理内存警告：算决策 → 在 UI 线程执行驱逐/收缩 → 发布事件。
    /// 返回决策本身（调用方可据此显示提示或写诊断日志）。
    /// </summary>
    public MemoryPressureDecision OnMemoryPressure(
        MemoryPressureLevel level,
        string? activeTabId,
        IReadOnlyList<string> tabs,
        IReadOnlyCollection<string> liveViews)
    {
        MemoryPressureDecision decision;
        lock (gate)
        {
            pressure = level;
            decision = memoryPolicy.Decide(level, activeTabId, tabs, liveViews);
        }

        if (decision.IsEmpty)
        {
            Publish();
            return decision;
        }

        void Apply()
        {
            foreach (string tabId in decision.EvictViews) terminal.EvictView(tabId);
            foreach (KeyValuePair<string, int> pair in decision.HistoryBudgetBytes)
                terminal.TrimHistory(pair.Key, pair.Value);
            MemoryPlanIssued?.Invoke(decision);
        }

        if (ui.IsMainThread) Apply();
        else ui.Post(Apply);

        Publish();
        return decision;
    }

    private bool IsScreenOn { get { lock (gate) return screenOn; } }

    private bool IsMetered() { lock (gate) return metered; }

    private void Publish()
    {
        AppLifecycleSnapshot snapshot;
        lock (gate) snapshot = SnapshotLocked();
        Changed?.Invoke(snapshot);
    }
}
