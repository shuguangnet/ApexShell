// src/Mobile/Platform/Lifecycle/HostAdapters.cs（新增）
using ApexShell.Mobile.Features.Files;
using ApexShell.Mobile.Features.Monitor;
using ApexShell.Mobile.Platform;
using ApexShell.Mobile.Security;
using ApexShell.Mobile.Security.Resilience;
using Microsoft.Maui.ApplicationModel;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary><c>IUiDispatcher</c> 的 MAUI 实现（T2 行 844-845 的同一套调用）。</summary>
internal sealed class MauiUiDispatcher : IUiDispatcher
{
    public bool IsMainThread => MainThread.IsMainThread;

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (MainThread.IsMainThread) action();
        else MainThread.BeginInvokeOnMainThread(action);
    }

    /// <summary>
    /// <c>MainThread.InvokeOnMainThreadAsync(Func&lt;Task&gt;)</c>：已在 UI 线程时直接执行（返回已完成任务），
    /// 否则封送并等待完成。T3 已用同族重载（<c>MainThread.InvokeOnMainThreadAsync</c>，T3 行 2849）。
    /// </summary>
    public Task InvokeAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return MainThread.InvokeOnMainThreadAsync(work);
    }
}

/// <summary>终端端口：T6 的 <see cref="TerminalTabHost"/>（支持页面装配前的延迟安全访问）。</summary>
internal sealed class TerminalLifecycleAdapter(Func<TerminalTabHost?> hostProvider) : ITerminalLifecyclePort
{
    private readonly Func<TerminalTabHost?> hostProvider = hostProvider ?? throw new ArgumentNullException(nameof(hostProvider));

    public Task SuspendAllAsync(CancellationToken cancellationToken) =>
        hostProvider() is { } host ? host.OnSleepAsync() : Task.CompletedTask;

    public Task ResumeActiveAsync(CancellationToken cancellationToken) =>
        hostProvider() is { } host ? host.OnResumeAsync() : Task.CompletedTask;

    /// <summary>
    /// 驱逐一个标签的视图。**fire-and-forget 但观察异常**：内存警告回调不能等（等就 OOM）。
    /// </summary>
    public void EvictView(string tabId)
    {
        if (string.IsNullOrEmpty(tabId) || hostProvider() is null) return;
        _ = EvictSafelyAsync(tabId);
    }

    private async Task EvictSafelyAsync(string tabId)
    {
        if (hostProvider() is not { } host) return;
        try { await host.EvictViewAsync(tabId).ConfigureAwait(true); }
        catch (Exception error) when (error is InvalidOperationException or IOException or ObjectDisposedException) { }
    }

    public void TrimHistory(string tabId, int targetBytes)
    {
        if (string.IsNullOrEmpty(tabId) || targetBytes <= 0 || hostProvider() is not { } host) return;
        foreach (TerminalTabRuntime runtime in host.Runtimes)
        {
            if (!string.Equals(runtime.TabId, tabId, StringComparison.Ordinal)) continue;
            // T5 的 TerminalOutputPump.History 是 public；TrimTo 是 T10 对 T5 的增量（§4.2）。
            runtime.Controller.Pump.History.TrimTo(targetBytes);
            return;
        }
    }
}

/// <summary>
/// 监控端口：转发到 T9 的 <see cref="MonitorHost"/>。
/// <para>
/// <b>为什么需要 <paramref name="tabIds"/></b>：T9 的计量入口是 per-tab 的
/// <c>SetMeteredNetwork(string tabId, bool)</c>（T9 §2.9），而 <c>MonitorHost</c> 不暴露标签列表（F10-7）。
/// 标签列表从 T6 的 <c>TerminalTabController.OrderedIds</c>（T6 §3.2）取。
/// </para>
/// </summary>
internal sealed class MonitorLifecycleAdapter(
    MonitorHost monitor,
    Func<IReadOnlyList<string>> tabIds) : IMonitorLifecyclePort
{
    private readonly MonitorHost monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
    private readonly Func<IReadOnlyList<string>> tabIds = tabIds ?? throw new ArgumentNullException(nameof(tabIds));

    public void SetForeground(bool foreground) => monitor.SetForeground(foreground);

    public void SetScreenOn(bool screenOn) => monitor.SetScreenOn(screenOn);

    public void SetMeteredNetwork(bool metered)
    {
        foreach (string tabId in tabIds())
        {
            try { monitor.SetMeteredNetwork(tabId, metered); }
            catch (ObjectDisposedException) { return; }
        }
    }
}

/// <summary>SFTP 端口：转发到 T8 的 <see cref="SftpTerminalFilesHost"/> + 队列。</summary>
internal sealed class SftpLifecycleAdapter(
    Func<SftpTerminalFilesHost?> hostProvider,
    ITransferKeepAlive? keepAlive,
    IBackgroundGuard guard) : ISftpLifecyclePort
{
    private readonly Func<SftpTerminalFilesHost?> hostProvider = hostProvider ?? throw new ArgumentNullException(nameof(hostProvider));
    private readonly ITransferKeepAlive? keepAlive = keepAlive;
    // 必填：DefaultBackgroundGuard 只在 !IOS 下编译，不能在这里兜底（否则 iOS 编译失败）。
    private readonly IBackgroundGuard guard = guard ?? throw new ArgumentNullException(nameof(guard));

    public bool KeepAliveSupported => keepAlive is { Supported: true };

    public bool IsTransferring => hostProvider() is { } host && host.PendingTransferCount > 0;

    public int AbortForBackground() => hostProvider() is { } host ? host.AbortTransfersForBackground() : 0;

    /// <summary>
    /// iOS 短时收尾：在 <c>BeginBackgroundTask</c> 的 25s 预算内，
    /// (1) 中止并让队列走完取消收尾（<c>DiscardPartialAsync</c> + <c>Staging.Release</c>，T8 §2.7.2）；
    /// (2) 推进一轮泵，确保收尾真的执行完。
    /// </summary>
    public Task FlushAndCleanupAsync(CancellationToken cancellationToken) =>
        guard.RunAsync(async inner =>
        {
            if (hostProvider() is not { } host) return;
            host.AbortTransfersForBackground();
            await host.PumpAsync(inner).ConfigureAwait(false);
        }, cancellationToken);
}

/// <summary>
/// 凭据边界。**不缓存、不落盘**：
/// <list type="bullet">
/// <item>已保存凭据：走 Core 的 <c>ISshCredentials.Read</c>（T3 的 <c>MobileCredentials</c> 每次解密）；</item>
/// <item>用户本次手动输入的密码：只活在 <see cref="RememberManualSecret"/> 的内存字典里，切后台即清；</item>
/// <item>密钥库托管的私钥（<c>ManagedKeyId != null</c>）：空串是合法输入（<c>SshTransport.cs:92-100</c>），
///       不需要磁盘密码。</item>
/// </list>
/// </summary>
internal sealed class CredentialBoundaryAdapter(
    ISshCredentials credentials,
    Func<string, ServerProfile?> servers,
    Func<string, string?> manualSecret) : ICredentialBoundary
{
    private readonly ISshCredentials credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    private readonly Func<string, ServerProfile?> servers = servers ?? throw new ArgumentNullException(nameof(servers));
    private readonly Func<string, string?> manualSecret = manualSecret ?? throw new ArgumentNullException(nameof(manualSecret));

    public bool CanReconnectWithoutPrompt(string tabId)
    {
        ServerProfile? server = servers(tabId);
        if (server is null) return false;

        // 密钥库托管的私钥：SshTransport 用 keys.Open(id)，secret 传空串（SshTransport.cs:140-141）。
        if (server.Authentication == AuthenticationKind.PrivateKey && server.ManagedKeyId is not null) return true;

        if (!string.IsNullOrEmpty(manualSecret(tabId))) return true;

        // PrivateKey + KeyPath：无口令私钥是合法的，Read 为 null 也允许试一次；
        // 若私钥有口令而没保存，重连会抛 SshAuthenticationException → 分类为 AuthOrCredentialMissing
        // → Blocked（不会无限重试）。这是"允许一次、失败即停"的安全语义。
        if (server.Authentication == AuthenticationKind.PrivateKey) return true;

        return !string.IsNullOrEmpty(credentials.Read(server));
    }

    /// <summary>
    /// 释放会话级明文。Core 的 <c>ISshCredentials</c> 不缓存（T3 §2.7），
    /// 因此这里清的是 T10 自己引入的"用户手动输入缓存"（唯一一处会在内存里长期持有明文的地方）。
    /// </summary>
    public void ClearInMemorySecrets() => ClearManual?.Invoke();

    /// <summary>由 <see cref="ReconnectWorkerAdapter"/> 注入（清它的手动密码字典）。</summary>
    internal Action? ClearManual { get; set; }
}

/// <summary>
/// 重连闸门。
/// <para>
/// 进后台：**只**挂起正在自动拨号的 <see cref="ReconnectStatus.Waiting"/>/<see cref="ReconnectStatus.Connecting"/>
/// 标签（<see cref="SessionReconnectCoordinator.SuspendPendingForBackground"/>）；
/// 已连接的 <see cref="ReconnectStatus.Idle"/> 与"等用户处理"的 Blocked/Exhausted 都不动。
/// </para>
/// <para>
/// 回前台：对"进后台时确实挂起过"的标签走 <see cref="ForegroundTabPolicy"/> 三态决策 ——
/// 会话仍 <c>Connected</c> → <see cref="SessionReconnectCoordinator.ResumeConnected"/>（不重连、不弹框）；
/// 断过且凭据可用 → 立即重连；断过且无凭据 → Blocked（要一次密码）。
/// </para>
/// <para>
/// 线程：两个方法都必须 UI 线程（读 T6 的无锁字典 + 查 T5 的 State）。
/// 实现内自带 <c>ui.IsMainThread</c> 检查与 <c>Post</c> 兜底（评审阻断项 3）。
/// </para>
/// </summary>
internal sealed class ReconnectGateAdapter(
    SessionReconnectCoordinator coordinator,
    Func<string, bool> isTabConnected,
    IUiDispatcher ui) : ISshReconnectGate
{
    private readonly SessionReconnectCoordinator coordinator =
        coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    private readonly Func<string, bool> isTabConnected =
        isTabConnected ?? throw new ArgumentNullException(nameof(isTabConnected));
    private readonly IUiDispatcher ui = ui ?? throw new ArgumentNullException(nameof(ui));
    private readonly object gate = new();
    private readonly List<string> suspended = new();
    private CancellationToken lifetime = CancellationToken.None;

    internal void AttachLifetime(CancellationToken token) => lifetime = token;

    /// <summary>
    /// 进后台：由协调器只停"正在退避/连接/被拦/次数用尽"的标签，**Idle（会话还活着）不动**。
    /// <para>
    /// 为什么不能像首版那样对 `tabIds()` 全量 <c>Stop</c>：那会把一个活着的 Connected 会话
    /// 标成 Stopped，回前台又因为"没保存密码"被标成 Blocked → 无端弹密码框（评审阻断项 2）。
    /// </para>
    /// <para>线程前提：<see cref="AppLifecycleCoordinator"/> 已经用 <c>RunOnUi</c> 包住本调用；
    /// 这里再断言一次，避免将来有人从后台线程直接调（读 T6 的字典会并发崩）。</para>
    /// </summary>
    public void SuspendForBackground()
    {
        if (!ui.IsMainThread) { ui.Post(SuspendForBackground); return; }

        IReadOnlyList<string> pending = coordinator.SuspendPendingForBackground();
        lock (gate)
        {
            suspended.Clear();
            suspended.AddRange(pending);
        }
    }

    /// <summary>
    /// 回前台：只处理"进后台时确实有待恢复重连"的标签，并按
    /// <see cref="ForegroundTabPolicy"/> 的三态决策（活会话 → Idle；断过有凭据 → 重连；
    /// 断过无凭据 → Blocked 要密码）。
    /// </summary>
    public void ResumeFromForeground(Func<string, bool> canReconnectWithoutPrompt)
    {
        ArgumentNullException.ThrowIfNull(canReconnectWithoutPrompt);
        if (!ui.IsMainThread) { ui.Post(() => ResumeFromForeground(canReconnectWithoutPrompt)); return; }

        string[] snapshot;
        lock (gate)
        {
            snapshot = suspended.ToArray();
            suspended.Clear();
        }
        if (snapshot.Length == 0) return;

        foreach (string tabId in snapshot)
        {
            ForegroundTabAction action = ForegroundTabPolicy.Decide(
                connected: isTabConnected(tabId),
                suspendedForReconnect: true,     // 只记录过待恢复的标签（SuspendPendingForBackground 的返回值）
                credentialAvailable: canReconnectWithoutPrompt(tabId));

            switch (action)
            {
                case ForegroundTabAction.MarkIdle:
                    // 活会话：清掉 Stopped/Blocked 残留，**不重连、不要凭据**。
                    coordinator.ResumeConnected(tabId);
                    break;
                case ForegroundTabAction.Reconnect:
                    _ = coordinator.TriggerManualAsync(tabId, lifetime);
                    break;
                case ForegroundTabAction.RequireCredentials:
                    coordinator.Signal(tabId, null, new DisconnectContext(false, false, false, false), lifetime);
                    break;
                default:
                    coordinator.ResumeConnected(tabId);   // LeaveAlone：保持干净
                    break;
            }
        }
    }
}

/// <summary>
/// 真实重连：T6 的 <see cref="TerminalTabHost"/> + T5 的 <c>TerminalSessionController.ConnectAsync</c>。
/// <para>
/// <b>它是唯一一处</b>把"重连"变成"调用 T5"的地方。不 new <c>SshTransport</c>、不碰 <c>HostPins</c>、
/// 不建第二条隧道（否则同一主机出现两套 pin —— T8 §5.2.2 已明确否决）。
/// </para>
/// <para>
/// <b>手动密码缓存</b>：用户在某标签重新输入过一次密码后，存进 <c>manual</c> 字典（仅内存），
/// 让自动重连能用；切后台由 <see cref="CredentialBoundaryAdapter.ClearManual"/> 清空。
/// 绝不写盘（T3 红线）。
/// </para>
/// </summary>
internal sealed class ReconnectWorkerAdapter(
    TerminalTabHost host,
    Func<string, ServerProfile?> servers,
    Func<string, TerminalConnectionRequest> requestFor,
    ISshCredentials credentials,
    IUiDispatcher ui) : IReconnectWorker
{
    private readonly TerminalTabHost host = host ?? throw new ArgumentNullException(nameof(host));
    private readonly Func<string, ServerProfile?> servers = servers ?? throw new ArgumentNullException(nameof(servers));
    private readonly Func<string, TerminalConnectionRequest> requestFor =
        requestFor ?? throw new ArgumentNullException(nameof(requestFor));
    private readonly ISshCredentials credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    private readonly IUiDispatcher ui = ui ?? throw new ArgumentNullException(nameof(ui));
    private readonly object gate = new();
    private readonly Dictionary<string, string> manual = new(StringComparer.Ordinal);

    /// <summary>用户手动输入后调用（UI 线程）。仅供本类的重连使用。</summary>
    internal void RememberManualSecret(string tabId, string secret)
    {
        if (string.IsNullOrEmpty(tabId) || string.IsNullOrEmpty(secret)) return;
        lock (gate) manual[tabId] = secret;
    }

    internal string? ManualSecret(string tabId)
    {
        lock (gate) return manual.TryGetValue(tabId, out string? value) ? value : null;
    }

    internal void ClearManualSecrets()
    {
        lock (gate) manual.Clear();
    }

    /// <summary>
    /// 协调器在**后台线程**调用本方法（<see cref="SessionReconnectCoordinator"/> 的循环在
    /// <c>Task.Run</c> 里）。T6 的 <c>Runtimes</c> 是无锁字典、<c>RequestFor</c> 读同一个字典，
    /// T5 的 <c>ConnectAsync</c> 会 <c>slot.View?.Attach(this)</c> 并 ShowNotice —— 三者都必须在
    /// UI 线程（评审阻断项 3）。因此这里**先封送再执行**。
    /// </summary>
    public async Task<ReconnectAttempt> TryReconnectAsync(string tabId, CancellationToken cancellationToken)
    {
        ReconnectAttempt result = ReconnectAttempt.NeedsCredentials("重连未执行。");
        Task work = ui.InvokeAsync(async () =>
            result = await TryReconnectOnUiAsync(tabId, cancellationToken).ConfigureAwait(true));
        await work.ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// **必须在 UI 线程执行**（由 <see cref="IUiDispatcher.InvokeAsync"/> 保证）。
    /// <para>
    /// <c>ConnectAsync</c> 是全链路 async（T5 §1.12 明令禁止 <c>.Result/.Wait</c>），
    /// 所以"在 UI 线程启动它"不会阻塞 UI；`ConfigureAwait(true)` 让续体回 UI 线程，
    /// 后续读取 <c>Controller.State</c> 与 catch 分支都不在后台线程上碰视图。
    /// </para>
    /// </summary>
    private async Task<ReconnectAttempt> TryReconnectOnUiAsync(string tabId, CancellationToken cancellationToken)
    {
        ServerProfile? server = servers(tabId);
        if (server is null) return ReconnectAttempt.NeedsCredentials("找不到这个标签的服务器配置。");

        TerminalTabRuntime? runtime = null;
        foreach (TerminalTabRuntime candidate in host.Runtimes)
        {
            if (!string.Equals(candidate.TabId, tabId, StringComparison.Ordinal)) continue;
            runtime = candidate;
            break;
        }
        if (runtime is null) return ReconnectAttempt.NeedsCredentials("终端标签已关闭。");

        // T5 的状态机只允许从 Idle/Disconnected/Failed 重连（T5 §1.12 的 CanReconnect 是 private，
        // 这里用等价的公开 State 判断，不新增 API）。
        TerminalSessionState state = runtime.Controller.State;
        if (state is TerminalSessionState.Connected) return ReconnectAttempt.Success;
        if (state is not (TerminalSessionState.Idle or TerminalSessionState.Disconnected or TerminalSessionState.Failed))
            return ReconnectAttempt.Failed(DisconnectCause.Unknown, "终端正忙，稍后再试。");

        string? secret = ManualSecret(tabId);
        if (secret is null)
        {
            try { secret = credentials.Read(server); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return ReconnectAttempt.NeedsCredentials("无法读取已保存的凭据。");
            }
        }

        if (secret is null && server.Authentication != AuthenticationKind.PrivateKey)
            return ReconnectAttempt.NeedsCredentials("需要重新输入登录密码。");

        // 私钥路径：空串是合法输入（无口令私钥 / 密钥库托管），见 SshTransport.cs:92-100。
        // requestFor 复用 T6 已有的 RequestFor(tabId)（T6 §3.5 行 3629-3634），不重新拼请求，
        // 这样 Workspace/RememberSecret/路由参数与首次连接完全一致。
        TerminalConnectionRequest template = requestFor(tabId);
        TerminalConnectionRequest request = template with
        {
            Secret = secret ?? string.Empty,
            RememberSecret = false,   // 自动重连绝不触发"保存凭据"（用户没在这个时刻同意）
        };

        try
        {
            // ConfigureAwait(true)：保持 UI 上下文，续体与 catch 分支都在 UI 线程。
            await runtime.Controller.ConnectAsync(request, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            DisconnectCause cause = error is HostPinException
                ? DisconnectCause.HostKeyMismatch
                : error is Renci.SshNet.Common.SshAuthenticationException
                    ? DisconnectCause.AuthOrCredentialMissing
                    : DisconnectCause.NetworkDrop;
            return ReconnectAttempt.Failed(cause, error.Message);
        }

        return runtime.Controller.State == TerminalSessionState.Connected
            ? ReconnectAttempt.Success
            : ReconnectAttempt.Failed(DisconnectCause.Unknown, "连接未建立。");
    }
}

/// <summary>蜂窝联动：把重连协调器的计量事件转给监控端口。</summary>
internal sealed class MonitorMeteredSink(IMonitorLifecyclePort monitor) : IMeteredNetworkSink
{
    private readonly IMonitorLifecyclePort monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));

    public void OnMeteredNetworkChanged(bool metered) => monitor.SetMeteredNetwork(metered);
}

// src/Mobile/Platform/Lifecycle/HostAdapters.cs 的附加片段（同一文件）
internal sealed class ReconnectSftpRebinder(
    SftpTerminalFilesHost host,
    Func<string, ServerProfile?> servers,
    Func<string, Func<ITerminalSftpAnchor?>> anchorFor,
    Func<string, TerminalTabSyncPorts?> ports,
    Func<string, Func<string?>> secretFor,
    IUiDispatcher ui)
{
    /// <summary>
    /// 重连成功后：SFTP 的旧 anchor 已随旧通道释放，必须"关掉旧会话 + 用新 anchor 重新注册"。
    /// <para>
    /// <b>为什么必须整体重建</b>：<c>SftpTabSessions</c> 的 <c>control/transfer</c> 是延迟打开的
    /// <c>ISftpFileSession</c>，它们在建立时就把 <c>TerminalSession</c> 与 <c>SshRoute</c> 捕获了
    /// （T8 §1.6.3）；旧的 <c>RemoteFiles</c> 指向已 Dispose 的 <c>SftpClient</c>。保留它只会让
    /// 下一次列表操作抛 <c>ObjectDisposedException</c>。
    /// </para>
    /// <para>
    /// <b>线程（评审阻断项 3）</b>：<c>Reconnected</c> 事件在协调器的后台循环里触发；而
    /// <c>host.AnchorFor</c>（T6 的无锁字典）、<c>sftp.Register/Activate</c>（会改 VM 的
    /// <c>StatusText</c> 并触发 PropertyChanged）都必须在 UI 线程。因此本方法
    /// **只做封送**，真正的重绑定在 <see cref="Rebind"/> 里。
    /// </para>
    /// </summary>
    internal void OnReconnected(string tabId)
    {
        if (string.IsNullOrEmpty(tabId)) return;
        if (ui.IsMainThread) Rebind(tabId);
        else ui.Post(() => Rebind(tabId));   // 后台线程只投递；UI 线程执行时异常不会打断重连循环
    }

    private void Rebind(string tabId)
    {
        try
        {
            ServerProfile? server = servers(tabId);
            TerminalTabSyncPorts? syncPorts = ports(tabId);
            if (server is null || syncPorts is null) { host.Close(tabId); return; }

            host.Close(tabId);                                   // T8 的既有顺序（Detach → Abort → Drop → Dispose）
            Func<ITerminalSftpAnchor?> anchor = anchorFor(tabId); // 新通道的 anchor（重连已成功）
            host.Register(tabId, server, syncPorts, anchor, secretFor(tabId));
            host.Activate(tabId);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or ObjectDisposedException)
        {
            // 重绑定失败不回滚 SSH 重连（终端已经可用）；文件面板保持关闭，用户可手动打开。
        }
    }
}
