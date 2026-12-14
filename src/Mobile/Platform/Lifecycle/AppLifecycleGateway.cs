// src/Mobile/Platform/Lifecycle/AppLifecycleGateway.cs（新增）
using ApexShell.Mobile.Security.Resilience;
using Microsoft.Maui.Controls;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// 全局生命周期网关：把 MAUI 的 <see cref="Window"/> 事件 + 平台网络/内存/屏幕信号，
/// 统一转成 <see cref="AppLifecycleCoordinator"/> 的调用。
/// <para>
/// <b>为什么用 Window 事件而不是 <c>Application.OnSleep/OnResume</c></b>：
/// T2 的 <c>App.xaml.cs</c>（文档行 689-706）只有 <c>CreateWindow</c>，并没有覆盖
/// <c>OnSleep/OnResume</c>；T6 §3.7 计划加这 6 行，但其"已核实"的依据是 T2 文件（与原文不符，见 F10-3）。
/// <c>Window.Stopped/Resumed/Destroying</c> 是 .NET MAUI 的跨平台生命周期事件（与 T9 的
/// <c>IDispatcherTimer</c> 同级），本文件用它做**主路径**；T6 的 <c>OnSleep/OnResume</c> 作为
/// **幂等旁路**（协调器内部按 <c>phase</c> 去重），两路都调同一个方法，不会重复执行。
/// </para>
/// <para>
/// <b>顺序</b>：<c>Attach(window)</c> 必须在 <c>CreateWindow</c> 里、页面创建之前调用；
/// <c>Initialize()</c> 在 <c>MauiProgram</c> 里注册（构造端口与协调器），两者都只在 UI 线程执行一次。
/// </para>
/// </summary>
internal sealed class AppLifecycleGateway : IDisposable
{
    private static AppLifecycleGateway? current;

    private readonly AppLifecycleCoordinator coordinator;
    private readonly SessionReconnectCoordinator reconnect;
    private readonly MauiNetworkMonitor network;
    private readonly IBackgroundGuard backgroundGuard;
    private readonly Func<IReadOnlyList<string>> tabIds;
    private Window? window;
    private int disposed;

    private AppLifecycleGateway(
        AppLifecycleCoordinator coordinator,
        SessionReconnectCoordinator reconnect,
        MauiNetworkMonitor network,
        IBackgroundGuard backgroundGuard,
        Func<IReadOnlyList<string>> tabIds)
    {
        this.coordinator = coordinator;
        this.reconnect = reconnect;
        this.network = network;
        this.backgroundGuard = backgroundGuard;
        this.tabIds = tabIds;
    }

    /// <summary>UI 线程写一次（与 T9 的 <c>MonitorHostLocator</c> 同款纪律）。</summary>
    internal static AppLifecycleGateway? Current
    {
        get => Volatile.Read(ref current);
        private set => Volatile.Write(ref current, value);
    }

    internal AppLifecycleCoordinator Coordinator => coordinator;

    internal IBackgroundGuard BackgroundGuard => backgroundGuard;

    /// <summary>
    /// 构造并安装。**只允许 UI 线程调用**（`MauiProgram.CreateMauiApp` 的末尾）。
    /// 返回的实例需要 <see cref="Attach"/> 到一个 <see cref="Window"/>。
    /// </summary>
    internal static AppLifecycleGateway Install(
        AppLifecycleCoordinator coordinator,
        SessionReconnectCoordinator reconnect,
        Func<IReadOnlyList<string>> tabIds,
        IBackgroundGuard? guard = null)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(reconnect);
        ArgumentNullException.ThrowIfNull(tabIds);

        var gateway = new AppLifecycleGateway(
            coordinator,
            reconnect,
            new MauiNetworkMonitor(snapshot =>
            {
                // 先让重连协调器做"离线→在线提前唤醒"与计量联动，再让生命周期协调器更新 T9 采样。
                reconnect.ApplyNetwork(snapshot);
                coordinator.SetNetwork(snapshot);
            }),
            guard ?? CreateGuard(),
            tabIds);

        Current = gateway;
        gateway.network.Start();
        InstallMemorySource(gateway);
        return gateway;
    }

    private static IBackgroundGuard CreateGuard()
    {
#if IOS
        return new IosBackgroundGuard();
#else
        return new DefaultBackgroundGuard();
#endif
    }

    private static void InstallMemorySource(AppLifecycleGateway gateway)
    {
#if IOS
        var source = new IosMemoryWarningSource();
        source.Start(level => gateway.OnMemoryWarning(level));
        gateway.memorySource = source;
#else
        // Android 由 MainActivity.OnTrimMemory → MemoryPressureGateway.Report 驱动（§2.5）。
        MemoryPressureGateway.Install(level => gateway.OnMemoryWarning(level));
#endif
    }

#if IOS
    private IosMemoryWarningSource? memorySource;
#endif

    internal void OnMemoryWarning(MemoryPressureLevel level)
    {
        // 内存警告可能在任意线程（iOS 通知在主线程；Android OnTrimMemory 也在主线程）：
        // 决策是纯计算，执行经协调器的 IUiDispatcher。
        string? active = ActiveTabId;
        IReadOnlyList<string> tabs = tabIds();
        _ = coordinator.OnMemoryPressure(level, active, tabs, LiveViews());
    }

    /// <summary>T6 在切标签时写入（UI 线程）；仅用于"不要驱逐活跃标签"。</summary>
    internal string? ActiveTabId { get; set; }

    /// <summary>T6 的视图池当前活着的标签（UI 线程读）；没有视图池时返回空。</summary>
    internal Func<IReadOnlyCollection<string>>? LiveViewsProvider { get; set; }

    private IReadOnlyCollection<string> LiveViews() =>
        LiveViewsProvider?.Invoke() ?? Array.Empty<string>();

    internal void Attach(Window target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (this)
        {
            if (window is not null) return;
            window = target;
            target.Stopped += OnStopped;
            target.Resumed += OnResumed;
            target.Destroying += OnDestroying;
        }
    }

    private void OnStopped(object? sender, EventArgs e) => _ = HandleStoppedAsync();

    private async Task HandleStoppedAsync()
    {
        // 熄屏 vs 切后台：Android 可区分（PowerManager），iOS 一律按"进后台"处理。
        bool screenOn = ScreenIsOn();
        coordinator.SetScreenOn(screenOn);
        try
        {
            await coordinator.EnterBackgroundAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // 生命周期回调里抛异常会直接崩 App（Android 上无法捕获到 UI 线程外）：
            // 这里吞掉并保持"已进后台"的状态，下一次 Resumed 会重新同步。
        }
    }

    private void OnResumed(object? sender, EventArgs e) => _ = HandleResumedAsync();

    private async Task HandleResumedAsync()
    {
        coordinator.SetScreenOn(true);
        try
        {
            await coordinator.EnterForegroundAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void OnDestroying(object? sender, EventArgs e) => Dispose();

    private static bool ScreenIsOn()
    {
#if ANDROID
        return AndroidScreenProbe.IsInteractive();
#else
        return true;   // iOS 无法区分熄屏与切后台：按亮屏处理（监控仍会因 EnterBackground 停表）
#endif
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Window? target;
        lock (this)
        {
            target = window;
            window = null;
        }
        if (target is not null)
        {
            target.Stopped -= OnStopped;
            target.Resumed -= OnResumed;
            target.Destroying -= OnDestroying;
        }
#if IOS
        memorySource?.Dispose();
        memorySource = null;
#else
        MemoryPressureGateway.Install(null);
#endif
        network.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }
}

/// <summary>
/// Android <c>OnTrimMemory</c> 的静态出口（MainActivity 在 <c>ApexShell.Mobile</c> 命名空间，
/// 不应直接依赖业务协调器）。**只允许一个订阅者**（网关）；重复安装覆盖旧值。
/// </summary>
internal static class MemoryPressureGateway
{
    private static readonly object Gate = new();
    private static Action<MemoryPressureLevel>? handler;

    internal static void Install(Action<MemoryPressureLevel>? value)
    {
        lock (Gate) handler = value;
    }

    internal static void Report(MemoryPressureLevel level)
    {
        Action<MemoryPressureLevel>? current;
        lock (Gate) current = handler;
        current?.Invoke(level);
    }
}
