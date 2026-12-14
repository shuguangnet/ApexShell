using ApexShell.Mobile.Security;
using Microsoft.Maui.Dispatching;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Monitor;

/// <summary>
/// 监控的组合根（DI 单例）。
/// <para>
/// 与 T8 的 <c>SftpTerminalFilesHost</c> 同构：一个宿主、每标签一个 VM/引擎、
/// 一个泵、一个后台钩子。**不建立任何 SSH 连接**：
/// <paramref name="anchors"/> 就是 T8 的 <c>Register(..., Func&lt;ITerminalSftpAnchor?&gt; anchor, ...)</c>
/// 同一个委托（T8 §1.6.1 / §3.4.2，文档行 <c>2787</c>），因此终端/文件/监控共享同一条连接与路由。
/// </para>
/// <para>
/// 泵是"1 秒 tick + 引擎自己按策略节流"：<see cref="MonitorPollingPolicy"/> 决定真实间隔
/// （正常 3s / 蜂窝省流 8s / 手动 0），这样切后台、切标签、Exec 禁用三种停表都在同一处生效，
/// 不需要为每种状态维护一个 <see cref="IDispatcherTimer"/>。
/// </para>
/// </summary>
public sealed class MonitorHost : IDisposable
{
    private readonly object gate = new();
    private readonly DelegateMonitorSessionSource source;
    private readonly MonitorTabSessions tabs;
    private readonly Dictionary<string, MonitorViewModel> models = new(StringComparer.Ordinal);
    private readonly List<MonitorViewModel> ordered = [];
    private readonly CancellationTokenSource lifetime = new();

    private IDispatcherTimer? timer;
    private string? activeTabId;
    private bool screenOn = true;
    private int pumping;
    private bool disposed;

    public MonitorHost(
        Func<string, ITerminalSftpAnchor?> anchors,
        Func<string, ServerProfile?>? servers = null,
        MonitorEngineOptions? engineOptions = null)
    {
        source = new DelegateMonitorSessionSource(anchors, servers);
        tabs = new MonitorTabSessions(engineOptions);
    }

    /// <summary>当前激活标签（由页面 <see cref="Activate"/> 写入）。</summary>
    public string? ActiveTabId
    {
        get { lock (gate) return activeTabId; }
    }

    /// <summary>
    /// 注册（或取回）一个标签的 ViewModel。只允许在 UI 线程调用。
    /// 没有可用会话时不抛异常：注册一个"不可用"标签，VM 的 <c>BlockedText</c> 给出原因，
    /// 引擎首轮即 Blocked 并永久停表（<see cref="MonitorPollingReason.ExecChannelDisabled"/>）。
    /// </summary>
    public MonitorViewModel Register(string tabId, string hostName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);

        lock (gate)
        {
            // 必须在锁内首行检查：Dispose() 也在同一把锁里置 disposed 并清空 models，
            // 锁外检查会与 Dispose 交错，向已释放的宿主插入孤儿 VM 与引擎（评审阻断项 2(a)）。
            ObjectDisposedException.ThrowIf(disposed, this);
            if (models.TryGetValue(tabId, out MonitorViewModel? existing)) return existing;

            bool created = source.TryCreate(tabId, out IMonitorSession? session, out string? reason);
            MonitorTabSession tab = tabs.Register(tabId, hostName, session, reason);
            MonitorViewModel viewModel = new(tab, created ? null : reason);
            models[tabId] = viewModel;
            ordered.Add(viewModel);
            return viewModel;
        }
    }

    /// <summary>切标签：非激活标签立即停表（不等下一轮 tick）。</summary>
    public void Activate(string? tabId)
    {
        MonitorViewModel[] snapshot;
        lock (gate)
        {
            activeTabId = tabId;
            snapshot = ordered.ToArray();
        }

        tabs.Activate(tabId);
        foreach (MonitorViewModel viewModel in snapshot)
        {
            // 只负责"非激活标签立即停表"。PanelVisible 由 MonitorView.IsVisible / 页面生命周期写入，
            // 这里**不能**覆盖它：否则用户切到终端分段后再切回该标签，监控会永远不可见。
            bool isActive = string.Equals(viewModel.TabId, tabId, StringComparison.Ordinal);
            if (!isActive) viewModel.Tab.Engine.Pause();
        }
    }

    /// <summary>App 前后台钩子（页面 <c>OnDisappearing</c> 或 T10 的 <c>App.OnSleep</c> 调用）。</summary>
    public void SetForeground(bool foreground)
    {
        tabs.SetForeground(foreground);

        IDispatcherTimer? current;
        lock (gate) current = timer;

        if (current is null) return;
        if (foreground) current.Start();
        else current.Stop();
    }

    /// <summary>熄屏钩子（T10 的平台适配调用；T9 只提供入口）。</summary>
    public void SetScreenOn(bool value)
    {
        lock (gate) screenOn = value;
        tabs.SetScreenOn(value);
    }

    public void SetMeteredNetwork(string tabId, bool metered) => tabs.SetMeteredNetwork(tabId, metered);

    public void SetDataSaver(string tabId, bool dataSaver) => tabs.SetDataSaver(tabId, dataSaver);

    /// <summary>由页面在 <c>OnAppearing</c> 调用（每次幂等）。</summary>
    public void AttachDispatcher(IDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);

        lock (gate)
        {
            if (disposed || timer is not null) return;

            IDispatcherTimer created = dispatcher.CreateTimer();
            created.Interval = TimeSpan.FromSeconds(1);
            created.IsRepeating = true;
            created.Tick += OnTimerTick;
            created.Start();
            timer = created;
        }
    }

    /// <summary>一轮泵（单测/诊断可直接 await；正常由 1 秒计时器驱动）。</summary>
    public async Task PumpAsync()
    {
        if (disposed) return;
        if (Interlocked.Exchange(ref pumping, 1) != 0) return;

        try
        {
            MonitorViewModel[] snapshot;
            string? active;
            bool foregroundNow;
            bool screenNow;
            lock (gate)
            {
                snapshot = ordered.ToArray();
                active = activeTabId;
                foregroundNow = tabs.IsForeground;
                screenNow = screenOn;
            }

            foreach (MonitorViewModel viewModel in snapshot)
            {
                if (lifetime.IsCancellationRequested) return;

                bool isActive = string.Equals(viewModel.TabId, active, StringComparison.Ordinal);
                MonitorTabSession tab = viewModel.Tab;
                MonitorPollingInput input = tab.PollingInput(isActive, foregroundNow, screenNow);

                // 非激活标签也要走一次引擎：让引擎自己 Pause 并取消在途请求。
                await tab.Engine.TickAsync(input, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            Interlocked.Exchange(ref pumping, 0);
        }
    }

    /// <summary>关闭标签：先 Dispose VM（退订引擎事件），再关引擎。</summary>
    public void Close(string tabId)
    {
        MonitorViewModel? viewModel = null;
        lock (gate)
        {
            if (models.Remove(tabId, out MonitorViewModel? removed))
            {
                viewModel = removed;
                ordered.Remove(removed);
            }
            if (string.Equals(activeTabId, tabId, StringComparison.Ordinal)) activeTabId = null;
        }

        viewModel?.Dispose();
        tabs.Close(tabId);
    }

    public void Dispose()
    {
        IDispatcherTimer? current;
        MonitorViewModel[] snapshot;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            current = timer;
            timer = null;
            snapshot = ordered.ToArray();
            ordered.Clear();
            models.Clear();
        }

        if (current is not null)
        {
            current.Tick -= OnTimerTick;
            current.Stop();
        }

        lifetime.Cancel();
        foreach (MonitorViewModel viewModel in snapshot) viewModel.Dispose();
        tabs.Dispose();
        lifetime.Dispose();
    }

    private void OnTimerTick(object? sender, EventArgs e) => _ = PumpAsync();
}

/// <summary>
/// 组合根的注册点（避免 T9 去改 T2 的 <c>MauiProgram.cs</c>）。
/// <para>
/// T10 接线时只有两行：<c>MonitorHostLocator.Current = new MonitorHost(anchors, servers)</c>
/// 与 <c>builder.Services.AddSingleton(MonitorHostLocator.Current)</c>。
/// 在接线之前，<see cref="MonitorWorkspacePage"/> 会显示"没有可用的 SSH 连接"而不是崩溃。
/// </para>
/// </summary>
public static class MonitorHostLocator
{
    private static MonitorHost? current;

    public static MonitorHost? Current
    {
        get => Volatile.Read(ref current);
        set => Volatile.Write(ref current, value);
    }
}
