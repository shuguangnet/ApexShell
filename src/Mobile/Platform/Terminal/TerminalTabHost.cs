// src/Mobile/Platform/Terminal/TerminalTabHost.cs（新增）
using ApexShell.Mobile.Features.Files;
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 一个标签的运行时组合：视图槽 + 引擎控制器 + UI 命令路由。
/// </summary>
internal sealed class TerminalTabRuntime
{
    internal TerminalTabRuntime(string tabId, TerminalViewSlot slot, TerminalSessionController controller,
        TerminalUiCommandRouter router, Action<TerminalSessionState> stateHandler)
    {
        TabId = tabId;
        Slot = slot;
        Controller = controller;
        Router = router;
        StateHandler = stateHandler ?? throw new ArgumentNullException(nameof(stateHandler));
    }

    internal string TabId { get; }
    internal TerminalViewSlot Slot { get; }

    /// <summary>活跃视图。**注意**：T5 的 controller 没有公开 <c>View</c>，视图只能从 slot 取。</summary>
    internal ITerminalView? View => Slot.View;

    internal TerminalSessionController Controller { get; }
    internal TerminalUiCommandRouter Router { get; }

    /// <summary>
    /// 保存**同一个**委托实例，用于 <c>StateChanged -=</c>。
    /// <c>StateChanged</c> 是 <c>Action&lt;TerminalSessionState&gt;?</c>（单参），
    /// 而宿主的 <c>OnStateChanged(string, TerminalSessionState)</c> 是双参 → 直接 <c>-=</c> 会 CS0123。
    /// </summary>
    internal Action<TerminalSessionState> StateHandler { get; }
}

/// <summary>
/// 多标签宿主：把 T6 的纯托管状态机（<see cref="TerminalTabController"/>、
/// <see cref="TerminalViewPool"/>）接到 MAUI 的布局与 T5 的引擎上。
/// <para>
/// 这是**唯一**允许同时看到"标签、视图、控制器"的类型；所有顺序约束都写在本类的
/// `ActivateAsync` / `CloseTabAsync` / `OnSleepAsync` 三个方法里。
/// </para>
/// </summary>
internal sealed class TerminalTabHost
{
    private readonly TerminalTabController tabs;
    private readonly TerminalViewPool pool;
    private readonly MauiTerminalViewFactory factory;
    private readonly ITerminalClipboard clipboard;
    private readonly ITerminalUiHost ui;
    private readonly ITerminalCommandLibrary library;
    private readonly WorkspaceComposition composition;
    private readonly Func<ServerProfile, TerminalConnectionRequest> requestFor;
    // 标签 → 主机配置：requestFor 需要 ServerProfile（凭据/路由都挂在它上面），
    // 而 TerminalSessionController 的连接请求只认 tabId 之外的业务对象。
    private readonly Dictionary<string, ServerProfile> servers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TerminalTabRuntime> runtimes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TerminalTabSyncPorts> syncPorts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TerminalSessionSyncAdapter> syncAdapters = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();

    internal TerminalTabHost(
        TerminalTabController tabs,
        TerminalViewPool pool,
        MauiTerminalViewFactory factory,
        ITerminalClipboard clipboard,
        ITerminalUiHost ui,
        ITerminalCommandLibrary library,
        WorkspaceComposition composition,
        Func<ServerProfile, TerminalConnectionRequest> requestFor)
    {
        this.tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
        this.pool = pool ?? throw new ArgumentNullException(nameof(pool));
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
        this.library = library ?? throw new ArgumentNullException(nameof(library));
        this.composition = composition ?? throw new ArgumentNullException(nameof(composition));
        this.requestFor = requestFor ?? throw new ArgumentNullException(nameof(requestFor));
    }

    /// <summary>命令历史与快捷命令（页面的历史面板从这里取数据）。</summary>
    internal ITerminalCommandLibrary CommandLibrary => library;

    internal TerminalTabController Tabs => tabs;
    internal TerminalViewPool Pool => pool;
    internal CancellationToken Lifetime => lifetime.Token;

    /// <summary>所有已装配的标签运行时（页面需要遍历以应用全局字号；只读快照）。</summary>
    internal IReadOnlyList<TerminalTabRuntime> Runtimes => runtimes.Values.ToArray();

    /// <summary>活跃标签的运行时（无标签 → null）。页面通过它拿 <c>Slot.View</c> 与 <c>Controller</c>。</summary>
    internal TerminalTabRuntime? ActiveRuntime =>
        tabs.ActiveId is { } active && runtimes.TryGetValue(active, out TerminalTabRuntime? runtime)
            ? runtime
            : null;

    /// <summary>活跃标签的 UI 命令路由（应用内长按菜单用）。</summary>
    internal TerminalUiCommandRouter? ActiveRouter => ActiveRuntime?.Router;

    /// <summary>T8/T9/T10 的只读 SFTP/监控锚点（UI 线程调用）。</summary>
    internal ITerminalSftpAnchor? AnchorFor(string tabId) =>
        runtimes.TryGetValue(tabId, out TerminalTabRuntime? runtime) ? runtime.Controller.Anchor : null;

    /// <summary>T9/T10 读取标签所属服务器配置（UI 线程调用）。</summary>
    internal ServerProfile? ServerFor(string tabId) =>
        runtimes.ContainsKey(tabId) && servers.TryGetValue(tabId, out ServerProfile? server) ? server : null;

    /// <summary>T11/T10 读取标签在文件侧的目录联动端口（UI 线程调用）。</summary>
    internal TerminalTabSyncPorts? SyncPortsFor(string tabId) =>
        syncPorts.TryGetValue(tabId, out TerminalTabSyncPorts? ports) ? ports : null;

    internal event Action<string?>? ActiveChanged;

    /// <summary>T11：标签关闭多播事件（避免覆盖外部的 SyncDetach）。</summary>
    internal event Action<string>? TabClosed;

    /// <summary>T11 C-03：向重连协调器广播详细会话状态与最后异常（UI 线程触发）。</summary>
    internal event Action<string, TerminalSessionState, Exception?>? StateChangedDetailed;

    /// <summary>打开一个标签并立即连接（新标签总是连接最快的那一个）。</summary>
    internal async Task<TerminalTab> OpenAsync(ServerProfile server, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(server);
        TerminalTab tab = tabs.Open(server.Id, server.Name);
        servers[tab.Id] = server;
        await ActivateAsync(tab.Id, token).ConfigureAwait(true);
        return tab;
    }

    /// <summary>把 tabId 映射回主机配置（连接/重连都要用它构造 <c>TerminalConnectionRequest</c>）。</summary>
    internal TerminalConnectionRequest RequestFor(string tabId) =>
        servers.TryGetValue(tabId, out ServerProfile? server)
            ? requestFor(server)
            : throw new InvalidOperationException("标签缺少主机配置：" + tabId);

    /// <summary>
    /// 切到某个标签：池决策 → 平台容器同步 → 可见性 → 连接或重建。
    /// <para>顺序不可交换：必须先建视图（`slot.View` 非空）再 `ConnectAsync`（T5 会在 view 为 null 时抛）。</para>
    /// </summary>
    internal async Task ActivateAsync(string tabId, CancellationToken token)
    {
        if (!tabs.Activate(tabId)) return;
        ActiveChanged?.Invoke(tabId);
        string[] ordered = tabs.OrderedIds;

        TerminalPoolApplyResult applied = await pool.ApplyAsync(ordered, tabId, token).ConfigureAwait(true);

        foreach (string evicted in applied.Evicted)
            await factory.ReleaseAsync(evicted).ConfigureAwait(true);

        // 可见性：活跃 true，其余 false（预热视图不接收触摸、不抢焦点，但仍在池里保持"热"）。
        foreach (string liveTab in pool.LiveTabs)
            await factory.SetVisibleAsync(liveTab, string.Equals(liveTab, tabId, StringComparison.Ordinal))
                .ConfigureAwait(true);

        TerminalTabRuntime runtime = EnsureRuntime(tabId);
        if (!pool.TryGet(tabId, out ITerminalView? view) || view is null)
        {
            tabs.SetState(tabId, TerminalTabState.Failed);
            await ui.ShowStatusAsync(MobileStrings.T("终端页面尚未创建。"), token).ConfigureAwait(true);
            return;
        }

        // 关键：槽里已经是这个视图时**不能**再 Replace（T5 的 RebuildAsync 会把 Replace 返回的旧视图 Dispose，
        // 若“旧视图”就是自己，会刚建好就销毁）。因此三种情况分开处理。
        bool sameView = ReferenceEquals(runtime.Slot.View, view);
        await runtime.Controller.SetViewVisibleAsync(true, token).ConfigureAwait(true);

        if (runtime.Controller.State is TerminalSessionState.Connected or TerminalSessionState.Recovering)
        {
            // 会话还活着但槽里是旧视图（被驱逐过/进程被杀）→ RebuildAsync（内部做 Replace + 回放 + 外观重放）。
            if (!sameView) await runtime.Controller.RebuildAsync(view, token).ConfigureAwait(true);
        }
        else if (runtime.Controller.State == TerminalSessionState.Idle)
        {
            // 首次连接：T5 的 ConnectAsync 要求 slot.View 非空，所以先放视图再连接。
            runtime.Slot.Replace(view);
            await runtime.Controller.ConnectAsync(RequestFor(tabId), token).ConfigureAwait(true);
        }
        else
        {
            // Disconnected/Failed：只把视图放进槽，等用户点“重新连接”（不自动重连）。
            if (!sameView) runtime.Slot.Replace(view);
        }

        // 预热标签暂停推流（只记历史），避免 2 个 WebView 同时解码输出。
        foreach (string liveTab in pool.LiveTabs)
        {
            if (string.Equals(liveTab, tabId, StringComparison.Ordinal)) continue;
            if (runtimes.TryGetValue(liveTab, out TerminalTabRuntime? other))
                await other.Controller.SetViewVisibleAsync(false, token).ConfigureAwait(true);
        }
    }

    private TerminalTabRuntime EnsureRuntime(string tabId)
    {
        if (runtimes.TryGetValue(tabId, out TerminalTabRuntime? existing)) return existing;

        var slot = new TerminalViewSlot();
        TerminalTabRuntime? runtime = null;
        TerminalUiCommandRouter router = new(
            clipboard,
            ui,
            // 视图只能从 slot 取：T5 的 TerminalSessionController 没有公开 View 属性（评审阻断项 1）。
            downlink: () => runtime?.Slot.View as ITerminalUiDownlink,
            context: () => new TerminalMenuContext(
                Connected: runtime?.Controller.State == TerminalSessionState.Connected,
                CanReconnect: runtime is not null && CanReconnect(runtime.Controller)),
            translate: MobileStrings.T,
            reconnect: () => ReconnectAsync(tabId))
        {
            ControlSender = (control, token) => runtime is null
                ? Task.CompletedTask
                : runtime.Controller.SendControlAsync(control, token),
            // 草稿"粘贴并执行"的回车：必须走 SendTextAsync（bracketed paste 之外），见 §2.6/§2.7。
            RawSender = (text, token) => runtime is null
                ? Task.CompletedTask
                : runtime.Controller.SendTextAsync(text, token),
        };
        // T7/T8/T9 的钩子：T6 只发事件，不消费。
        router.WorkingDirectoryChanged += path => WorkingDirectoryChanged?.Invoke(tabId, path);
        router.PromptPathChanged += (user, path) => PromptPathChanged?.Invoke(tabId, user, path);

        // 两个对话框都套 OffThread 适配器：即使将来有人在 UI 线程上触发连接，
        // 阻塞点也会落在调用线程而不是 UI 线程（§2.7.2 的死锁防线）。
        TerminalSessionController controller = TerminalRuntime.Create(
            composition,
            slot,
            router,
            new OffThreadHostKeyPrompt(new MauiHostKeyPrompt()),
            new OffThreadProxyPrompt(new MauiProxyPasswordPrompt()));

        // 保存委托实例：CloseTabAsync/DisposeAsync 必须用**同一个**实例退订（CS0123 修复）。
        Action<TerminalSessionState> stateHandler = state => OnStateChanged(tabId, state);
        controller.StateChanged += stateHandler;

        runtime = new TerminalTabRuntime(tabId, slot, controller, router, stateHandler);
        runtimes[tabId] = runtime;

        var syncAdapter = new TerminalSessionSyncAdapter(controller, router, MainThread.BeginInvokeOnMainThread);
        syncAdapters[tabId] = syncAdapter;
        string? loginUser = servers.TryGetValue(tabId, out ServerProfile? srv) ? srv.Username : null;
        syncPorts[tabId] = new TerminalTabSyncPorts(syncAdapter, syncAdapter, syncAdapter, loginUser);

        SyncAttach?.Invoke(tabId, controller, router);
        return runtime;
    }

    private void OnStateChanged(string tabId, TerminalSessionState state)
    {
        TerminalTabState mapped = state switch
        {
            TerminalSessionState.Idle => TerminalTabState.Idle,
            TerminalSessionState.Connecting => TerminalTabState.Connecting,
            TerminalSessionState.Connected => TerminalTabState.Connected,
            TerminalSessionState.Recovering => TerminalTabState.Recovering,
            TerminalSessionState.Disconnected => TerminalTabState.Disconnected,
            TerminalSessionState.Failed => TerminalTabState.Failed,
            _ => TerminalTabState.Idle,
        };
        MainThread.BeginInvokeOnMainThread(() =>
        {
            tabs.SetState(tabId, mapped);
            Exception? lastError = runtimes.TryGetValue(tabId, out TerminalTabRuntime? rt) ? rt.Controller.LastError : null;
            StateChangedDetailed?.Invoke(tabId, state, lastError);
        });
    }

    private static bool CanReconnect(TerminalSessionController controller) =>
        controller.State is TerminalSessionState.Idle or TerminalSessionState.Disconnected
            or TerminalSessionState.Failed;

    /// <summary>断开标签的连接（保留标签与视图，用户可再点"重新连接"）。</summary>
    internal async Task DisconnectAsync(string tabId)
    {
        if (!runtimes.TryGetValue(tabId, out TerminalTabRuntime? runtime)) return;
        await runtime.Controller.DisconnectAsync().ConfigureAwait(true);
        tabs.SetState(tabId, TerminalTabState.Disconnected);
    }

    internal async Task ReconnectAsync(string tabId)
    {
        if (!runtimes.TryGetValue(tabId, out TerminalTabRuntime? runtime)) return;
        if (!CanReconnect(runtime.Controller)) return;
        await runtime.Controller.ConnectAsync(RequestFor(tabId), lifetime.Token).ConfigureAwait(true);
    }

    /// <summary>关闭标签。顺序：视图 → 控制器 → 标签 → 预热新邻居。</summary>
    internal async Task CloseTabAsync(string tabId, CancellationToken token)
    {
        TerminalClosePlan? plan = tabs.PlanClose(tabId);
        if (plan is null) return;
        if (plan.ShouldConfirm)
        {
            bool confirmed = await ui.ConfirmAsync(
                MobileStrings.T("关闭这个标签会断开正在进行中的连接。"), token).ConfigureAwait(true);
            if (!confirmed) return;
        }

        await pool.DiscardAsync(tabId, token).ConfigureAwait(true);
        await factory.ReleaseAsync(tabId).ConfigureAwait(true);
        if (runtimes.Remove(tabId, out TerminalTabRuntime? runtime))
        {
            SyncDetach?.Invoke(tabId);
            TabClosed?.Invoke(tabId);
            syncPorts.Remove(tabId);
            if (syncAdapters.Remove(tabId, out TerminalSessionSyncAdapter? adapter)) adapter.Dispose();
            runtime.Controller.StateChanged -= runtime.StateHandler;   // 同一个实例，CS0123 修复
            await runtime.Controller.DisposeAsync().ConfigureAwait(true);
        }
        servers.Remove(tabId);
        tabs.Close(tabId, out string? nextActiveId);
        if (nextActiveId is not null) await ActivateAsync(nextActiveId, token).ConfigureAwait(true);
    }

    /// <summary>前后台：进后台停止所有推流（T5 §3.3），回前台恢复活跃标签并用历史追赶。</summary>
    internal async Task OnSleepAsync()
    {
        foreach (TerminalTabRuntime runtime in runtimes.Values)
            await runtime.Controller.SetViewVisibleAsync(false, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// 回前台：**直接重建活跃标签的视图**（§3.6 的推荐方案）。
    /// <para>
    /// 为什么不做“存活探测”：iOS 的 WebContent 进程终止只能通过被 MAUI 占用的
    /// <c>WKNavigationDelegate</c> 观察（F6-1），协议探测只能在“有在途输出”时才有信号；而回放历史
    /// 一次 ≤512KB（实测 &lt; 80ms），直接重建的代价远小于一次假阴性带来的白屏。
    /// 这一取舍列入真机项 M-T6-P3。
    /// </para>
    /// </summary>
    internal async Task OnResumeAsync()
    {
        if (tabs.ActiveId is not { } active) return;
        // RebuildAsync 内部已经是 Discard → Release → ActivateAsync（含 ApplyAsync 与可见性），
        // 这里**不能**再调一次 ActivateAsync：那会把 pool.ApplyAsync 与 SetViewVisibleAsync(true)
        // 连同历史回放整段执行两遍（评审阻断项 4）。
        await RebuildAsync(active).ConfigureAwait(true);
    }

    /// <summary>平台回调/生命周期探测触发的重建（不重连）。</summary>
    internal async Task RebuildAsync(string tabId)
    {
        if (!runtimes.TryGetValue(tabId, out TerminalTabRuntime? runtime)) return;
        if (runtime.Controller.State is not (TerminalSessionState.Connected or TerminalSessionState.Recovering))
            return;
        // 让池认为该标签没有活视图 → 下一次 ApplyAsync 会 Create 一个新的（代数 +1）。
        await pool.DiscardAsync(tabId, CancellationToken.None).ConfigureAwait(true);
        await factory.ReleaseAsync(tabId).ConfigureAwait(true);
        await ActivateAsync(tabId, CancellationToken.None).ConfigureAwait(true);
    }

    /// <summary>T10 内存压力驱逐：只释放视图、保留历史回放，不重建、不动 SSH 会话。</summary>
    internal async Task EvictViewAsync(string tabId)
    {
        if (!runtimes.TryGetValue(tabId, out TerminalTabRuntime? runtime)) return;
        if (runtime.Controller.State is not (TerminalSessionState.Connected or TerminalSessionState.Recovering)) return;
        await runtime.Controller.SetViewVisibleAsync(false, CancellationToken.None).ConfigureAwait(true);
        await pool.DiscardAsync(tabId, CancellationToken.None).ConfigureAwait(true);
        await factory.ReleaseAsync(tabId).ConfigureAwait(true);
    }

    /// <summary>事件钩子（T7/T8/T9 订阅；T6 不消费）。</summary>
    internal event Action<string, string>? WorkingDirectoryChanged;
    internal event Action<string, string, string>? PromptPathChanged;
    internal Action<string, TerminalSessionController, TerminalUiCommandRouter>? SyncAttach { get; set; }
    internal Action<string>? SyncDetach { get; set; }

    internal async Task DisposeAsync()
    {
        lifetime.Cancel();
        foreach (string tabId in new List<string>(runtimes.Keys))
        {
            SyncDetach?.Invoke(tabId);
            TabClosed?.Invoke(tabId);
        }
        foreach (TerminalSessionSyncAdapter adapter in syncAdapters.Values) adapter.Dispose();
        syncAdapters.Clear();
        syncPorts.Clear();
        foreach (TerminalTabRuntime runtime in runtimes.Values)
        {
            runtime.Controller.StateChanged -= runtime.StateHandler;
            try { await runtime.Controller.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is InvalidOperationException or IOException) { }
        }
        runtimes.Clear();
        servers.Clear();
        await pool.DisposeAsync().ConfigureAwait(false);
        tabs.Clear();
    }
}
