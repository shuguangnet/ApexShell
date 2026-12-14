using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>一个标签的监控状态（会话 + 引擎 + UI 开关），**不跨标签共享**。</summary>
public sealed class MonitorTabSession
{
    internal MonitorTabSession(string tabId, string hostName, IMonitorSession session, MonitorEngine engine)
    {
        TabId = tabId;
        HostName = hostName;
        Session = session;
        Engine = engine;
    }

    public string TabId { get; }

    public string HostName { get; }

    public IMonitorSession Session { get; }

    public MonitorEngine Engine { get; }

    public MonitorHistoryRing History => Engine.History;

    // 四个 UI 开关由主线程写、后台 Tick 线程读：用 volatile backing field 保证可见性
    // （bool 是合法的 volatile 类型；auto-property 无法加 volatile）。
    private volatile bool panelVisible;
    private volatile bool autoRefreshEnabled = true;
    private volatile bool meteredNetwork;
    private volatile bool dataSaver;

    /// <summary>监控视图是否在屏幕上（页面 <c>IsVisible</c> / 分段选中）。主线程写、Tick 线程读。</summary>
    public bool PanelVisible
    {
        get => panelVisible;
        set => panelVisible = value;
    }

    /// <summary>用户关掉"自动刷新"（只手动刷）。</summary>
    public bool AutoRefreshEnabled
    {
        get => autoRefreshEnabled;
        set => autoRefreshEnabled = value;
    }

    /// <summary>蜂窝网（由宿主注入的探测结果，默认 false）。</summary>
    public bool MeteredNetwork
    {
        get => meteredNetwork;
        set => meteredNetwork = value;
    }

    /// <summary>省流模式（用户开关或系统 Data Saver）。</summary>
    public bool DataSaver
    {
        get => dataSaver;
        set => dataSaver = value;
    }

    /// <summary>组装本标签的轮询输入（纯数据，供 <see cref="MonitorEngine.TickAsync"/>）。</summary>
    public MonitorPollingInput PollingInput(bool isActiveTab, bool isForeground, bool screenOn) =>
        new(
            PanelVisible: PanelVisible,
            IsActiveTab: isActiveTab,
            IsForeground: isForeground,
            ScreenOn: screenOn,
            ExecChannelDisabled: Engine.IsExecDisabled,
            MeteredNetwork: MeteredNetwork,
            DataSaver: DataSaver,
            AutoRefreshEnabled: AutoRefreshEnabled);
}

/// <summary>一个标签的 Tick 结果。</summary>
public sealed record MonitorTabOutcome(string TabId, MonitorEngineOutcome Outcome);

/// <summary>一轮多标签 Tick 的汇总。</summary>
public sealed record MonitorTickReport(IReadOnlyList<MonitorTabOutcome> Tabs)
{
    public int Sampled => Tabs.Count(static item => item.Outcome == MonitorEngineOutcome.Sampled);
    public int Paused => Tabs.Count(static item => item.Outcome == MonitorEngineOutcome.Paused);
    public int Blocked => Tabs.Count(static item => item.Outcome == MonitorEngineOutcome.Blocked);
    public int Failed => Tabs.Count(static item => item.Outcome == MonitorEngineOutcome.Failed);
}

/// <summary>
/// 多标签监控组合根（纯托管，MAUI 层只做视图与生命周期转接）。
/// <para>
/// 隔离项与 T8 的 <c>SftpTerminalFilesHost</c> 同构：
/// 每标签一个 <see cref="MonitorEngine"/>、一个 <see cref="MonitorHistoryRing"/>、一份开关状态；
/// 只有**激活 + 可见 + 前台**的标签才会真正读远端（<see cref="TickAsync"/> 的循环）。
/// </para>
/// <para>
/// 并发纪律：<c>tabsGate</c> 内只做字典操作与数组快照，**不 await、不 Invoke、不 Dispose**；
/// 所有引擎调用都在锁外的快照上执行（T8 §5.1 阻断 4(a) 的同一条规则）。
/// </para>
/// <para>
/// 所有权：本类**不 Dispose** <see cref="IMonitorSession"/>（属于 T5 的终端通道），
/// 只 Dispose 自己的引擎。
/// </para>
/// </summary>
public sealed class MonitorTabSessions : IDisposable
{
    private readonly object tabsGate = new();
    private readonly Dictionary<string, MonitorTabSession> tabs = new(StringComparer.Ordinal);
    private readonly MonitorEngineOptions? engineOptions;

    private string? activeTabId;
    private bool foreground = true;
    private bool screenOn = true;
    private bool disposed;

    public MonitorTabSessions(MonitorEngineOptions? engineOptions = null)
    {
        this.engineOptions = engineOptions;
    }

    public string? ActiveTabId
    {
        get { lock (tabsGate) return activeTabId; }
    }

    public bool IsForeground
    {
        get { lock (tabsGate) return foreground; }
    }

    public int Count
    {
        get { lock (tabsGate) return tabs.Count; }
    }

    /// <summary>
    /// 注册一个标签。幂等：同一 tabId 重复注册返回同一实例（与 T8 <c>Register</c> 同语义）。
    /// <paramref name="session"/> 为 null 时用 <see cref="UnavailableMonitorSession"/> 占位，
    /// 这样"未连接"与"Exec 关闭"走同一条代码路径（第一次 Tick 即 Blocked，不重试）。
    /// </summary>
    public MonitorTabSession Register(string tabId, string hostName, IMonitorSession? session, string? unavailableReason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);

        lock (tabsGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (tabs.TryGetValue(tabId, out MonitorTabSession? existing)) return existing;

            IMonitorSession actual = session ?? new UnavailableMonitorSession(
                string.IsNullOrWhiteSpace(unavailableReason) ? MonitorSessionUnavailable.NotConnected : unavailableReason);
            MonitorEngine engine = new(actual, engineOptions);
            MonitorTabSession created = new(tabId, string.IsNullOrWhiteSpace(hostName) ? tabId : hostName, actual, engine);
            tabs[tabId] = created;
            return created;
        }
    }

    public MonitorTabSession? Find(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return null;
        lock (tabsGate) return tabs.TryGetValue(tabId, out MonitorTabSession? tab) ? tab : null;
    }

    /// <summary>切标签：非激活标签下一轮就会 Pause（并取消在途请求）。</summary>
    public void Activate(string? tabId)
    {
        lock (tabsGate) activeTabId = tabId;
    }

    public void SetVisible(string tabId, bool visible)
    {
        MonitorTabSession? tab;
        lock (tabsGate) tabs.TryGetValue(tabId, out tab);
        if (tab is null) return;
        tab.PanelVisible = visible;

        // 立刻停表，不等下一轮 Tick：用户切走的瞬间就应停（省电）。
        if (!visible) tab.Engine.Pause();
    }

    /// <summary>App 前后台。切后台时**立即**暂停所有标签（<c>OnBackground(true)</c>）。</summary>
    public void SetForeground(bool value)
    {
        MonitorTabSession[] snapshot;
        lock (tabsGate)
        {
            foreground = value;
            snapshot = tabs.Values.ToArray();
        }

        if (value) return;
        foreach (MonitorTabSession tab in snapshot) tab.Engine.Pause();
    }

    public void SetScreenOn(bool value)
    {
        MonitorTabSession[] snapshot;
        lock (tabsGate)
        {
            screenOn = value;
            snapshot = tabs.Values.ToArray();
        }

        if (value) return;
        foreach (MonitorTabSession tab in snapshot) tab.Engine.Pause();
    }

    public void SetMeteredNetwork(string tabId, bool metered)
    {
        MonitorTabSession? tab;
        lock (tabsGate) tabs.TryGetValue(tabId, out tab);
        if (tab is not null) tab.MeteredNetwork = metered;
    }

    public void SetDataSaver(string tabId, bool dataSaver)
    {
        MonitorTabSession? tab;
        lock (tabsGate) tabs.TryGetValue(tabId, out tab);
        if (tab is not null) tab.DataSaver = dataSaver;
    }

    public void SetAutoRefresh(string tabId, bool enabled)
    {
        MonitorTabSession? tab;
        lock (tabsGate) tabs.TryGetValue(tabId, out tab);
        if (tab is null) return;
        tab.AutoRefreshEnabled = enabled;
        if (!enabled) tab.Engine.Pause();
    }

    /// <summary>
    /// 一轮：对每个标签调用一次引擎（引擎自己判策略、单飞、取消在途）。
    /// 串行执行（不是 <c>Task.WhenAll</c>）：同一 SSH 连接上的多条命令通道没有必要并行，
    /// 而且串行能让"激活标签优先"在下一轮版本里自然成立。
    /// </summary>
    public async Task<MonitorTickReport> TickAsync(CancellationToken cancellationToken)
    {
        MonitorTabSession[] snapshot;
        string? active;
        bool foregroundNow;
        bool screenNow;
        lock (tabsGate)
        {
            snapshot = tabs.Values.ToArray();
            active = activeTabId;
            foregroundNow = foreground;
            screenNow = screenOn;
        }

        List<MonitorTabOutcome> outcomes = new(snapshot.Length);
        foreach (MonitorTabSession tab in snapshot)
        {
            if (cancellationToken.IsCancellationRequested) break;

            bool isActive = string.Equals(tab.TabId, active, StringComparison.Ordinal);
            MonitorPollingInput input = tab.PollingInput(isActive, foregroundNow, screenNow);
            MonitorEngineOutcome outcome = await tab.Engine.TickAsync(input, cancellationToken).ConfigureAwait(false);
            outcomes.Add(new MonitorTabOutcome(tab.TabId, outcome));
        }

        return new MonitorTickReport(outcomes);
    }

    /// <summary>关闭标签：先摘出字典（锁内），再锁外 Dispose 引擎（可能触发取消回调）。</summary>
    public void Close(string tabId)
    {
        MonitorTabSession? tab;
        lock (tabsGate)
        {
            if (!tabs.Remove(tabId, out tab)) return;
            if (string.Equals(activeTabId, tabId, StringComparison.Ordinal)) activeTabId = null;
        }

        tab.Engine.Dispose();
    }

    public void Dispose()
    {
        string[] keys;
        lock (tabsGate)
        {
            if (disposed) return;
            disposed = true;
            keys = tabs.Keys.ToArray();
        }

        foreach (string key in keys) Close(key);
    }
}
