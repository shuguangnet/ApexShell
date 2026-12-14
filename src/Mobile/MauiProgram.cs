using ApexShell.Mobile.Features.Files;
using ApexShell.Mobile.Features.Monitor;
using ApexShell.Mobile.Platform;
using ApexShell.Mobile.Platform.Lifecycle;
using ApexShell.Mobile.Platform.Security;
using ApexShell.Mobile.Platform.Storage;
using ApexShell.Mobile.Security;
using ApexShell.Mobile.Security.Resilience;
using SshWorkbench.Core;

namespace ApexShell.Mobile;

public static class MauiProgram
{
    /// <summary>T10：<see cref="App.CreateWindow"/> 需要在 UI 生命周期最早的时刻拿网关。</summary>
    internal static IServiceProvider? Services { get; private set; }

    public static MauiApp CreateMauiApp()
    {
        MobileStrings.Initialize();
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

#if DEBUG
        builder.Services.AddHybridWebViewDeveloperTools();
#endif

        // ── T6/T11：纯托管与平台无关单例 ──
        builder.Services.AddSingleton<TerminalTabController>();
        builder.Services.AddSingleton(new TerminalViewPoolPolicy());
        builder.Services.AddSingleton<TerminalHostRegistry>();
        builder.Services.AddSingleton<ITerminalClipboard, MauiClipboard>();
        builder.Services.AddSingleton<ITerminalCommandLibrary, MauiCommandLibrary>();
        builder.Services.AddSingleton<IWorkspaceSyncProvider, DisabledSyncProvider>();

        // ── T10 (1) UI 封送 ──
        builder.Services.AddSingleton<MauiUiDispatcher>();

        // ── T10 (2) 后台收尾窗口 ──
        builder.Services.AddSingleton<IBackgroundGuard>(_ => CreateBackgroundGuard());

#if ANDROID
        // ── T10 (2b) 前台保活（替换 T8 占位）。仅当工作区已解锁且有宿主时读取挂起传输数 ──
        builder.Services.AddSingleton<ITransferKeepAlive>(services =>
            new AndroidForegroundTransferService(() =>
                WorkspaceCompositionHolder.TryGet() is null
                    ? 0
                    : services.GetRequiredService<SftpTerminalFilesHost>().PendingTransferCount));
#endif

        // ── T3/T8 存储与暂存契约 ──
        builder.Services.AddSingleton<IFreeSpaceProbe, MauiFreeSpaceProbe>();
        builder.Services.AddSingleton<ILocalPathPolicy, MobilePathPolicy>();
        builder.Services.AddSingleton<IFileStaging>(services => new PrivateDirectoryStaging(
            MauiKeyPaths.StagingDirectory, services.GetRequiredService<IFreeSpaceProbe>()));

        // ── T8 SFTP 宿主（解锁后构造；此前不触发） ──
        builder.Services.AddSingleton<SshTransport>(_ =>
        {
            WorkspaceComposition composition = WorkspaceCompositionHolder.Require();
            return new SshTransport(composition.Pins, composition.KeyLibrary);
        });
        builder.Services.AddSingleton<SftpTerminalFilesHost>(services =>
        {
            WorkspaceComposition composition = WorkspaceCompositionHolder.Require();
            return new SftpTerminalFilesHost(
                services.GetRequiredService<SshTransport>(),
                composition.Credentials,
                services.GetRequiredService<IFileStaging>(),
                services.GetRequiredService<ILocalPathPolicy>(),
                services.GetRequiredService<IFreeSpaceProbe>(),
                services.GetService<ITransferKeepAlive>());
        });

        // ── T10 (3) 重连 worker ──
        builder.Services.AddSingleton<ReconnectWorkerAdapter>(services =>
        {
            TerminalTabHost host = services.GetRequiredService<TerminalHostRegistry>().Require();
            WorkspaceComposition composition = WorkspaceCompositionHolder.Require();
            return new ReconnectWorkerAdapter(
                host,
                tabId => FindServer(composition, host, tabId),
                tabId => host.RequestFor(tabId),
                composition.Credentials,
                services.GetRequiredService<MauiUiDispatcher>());
        });

        // ── T10 (5) 监控宿主（使用延迟委托，冷启动构造安全） ──
        builder.Services.AddSingleton<MonitorHost>(services =>
        {
            var registry = services.GetRequiredService<TerminalHostRegistry>();
            var monitor = new MonitorHost(
                tabId => registry.TryGet()?.AnchorFor(tabId),
                tabId => registry.TryGet()?.ServerFor(tabId));
            MonitorHostLocator.Current = monitor;
            return monitor;
        });

        // ── T10 (4) 重连协调器 ──
        builder.Services.AddSingleton<SessionReconnectCoordinator>(services =>
        {
            var registry = services.GetRequiredService<TerminalHostRegistry>();
            var monitorHost = services.GetRequiredService<MonitorHost>();
            Func<IReadOnlyList<string>> tabIds = () => registry.TryGet()?.Tabs.OrderedIds ?? Array.Empty<string>();
            var metered = new MonitorMeteredSink(new MonitorLifecycleAdapter(monitorHost, tabIds));
            return new SessionReconnectCoordinator(
                new DeferredReconnectWorker(services),
                metered: metered);
        });

        // ── T10 (6) 生命周期网关（冷启动可在未解锁前安全 Attach(window)） ──
        builder.Services.AddSingleton<AppLifecycleGateway>(services =>
        {
            var registry = services.GetRequiredService<TerminalHostRegistry>();
            var monitorHost = services.GetRequiredService<MonitorHost>();
            var reconnect = services.GetRequiredService<SessionReconnectCoordinator>();
            var keepAlive = services.GetService<ITransferKeepAlive>();
            var guard = services.GetRequiredService<IBackgroundGuard>();
            var ui = services.GetRequiredService<MauiUiDispatcher>();

            Func<IReadOnlyList<string>> tabIds = () => registry.TryGet()?.Tabs.OrderedIds ?? Array.Empty<string>();
            Func<SftpTerminalFilesHost?> trySftp = () =>
                WorkspaceCompositionHolder.TryGet() is null ? null : services.GetRequiredService<SftpTerminalFilesHost>();
            Func<ReconnectWorkerAdapter?> tryWorker = () =>
                WorkspaceCompositionHolder.TryGet() is null || registry.TryGet() is null
                    ? null
                    : services.GetRequiredService<ReconnectWorkerAdapter>();
            Func<string, ServerProfile?> servers = tabId =>
            {
                WorkspaceComposition? comp = WorkspaceCompositionHolder.TryGet();
                TerminalTabHost? host = registry.TryGet();
                return comp is null || host is null ? null : FindServer(comp, host, tabId);
            };

            var credentialBoundary = new DeferredCredentialBoundary(servers, tryWorker);
            Func<string, bool> isTabConnected = tabId =>
                registry.TryGet()?.Runtimes.FirstOrDefault(r => r.TabId == tabId)?.Controller.State
                    == TerminalSessionState.Connected;
            var gate = new ReconnectGateAdapter(reconnect, isTabConnected, ui);

            var gateway = AppLifecycleGateway.Install(
                new AppLifecycleCoordinator(
                    new TerminalLifecycleAdapter(() => registry.TryGet()),
                    new MonitorLifecycleAdapter(monitorHost, tabIds),
                    new SftpLifecycleAdapter(trySftp, keepAlive, guard),
                    credentialBoundary,
                    gate,
                    ui),
                reconnect, tabIds, guard);

            gateway.LiveViewsProvider = () => registry.TryGet()?.Pool.LiveTabs ?? Array.Empty<string>();

            void BindHost(TerminalTabHost host)
            {
                host.ActiveChanged += tabId => gateway.ActiveTabId = tabId;
                host.StateChangedDetailed += (tabId, state, error) =>
                {
                    if (state is TerminalSessionState.Failed or TerminalSessionState.Disconnected)
                        reconnect.Signal(tabId, error, DisconnectContext.Default, host.Lifetime);
                    else if (state is TerminalSessionState.Connected)
                        reconnect.ResumeConnected(tabId);
                };
                host.TabClosed += tabId => reconnect.Forget(tabId);

                if (trySftp() is { } sftp && tryWorker() is { } worker)
                {
                    var rebinder = new ReconnectSftpRebinder(
                        sftp, servers,
                        tabId => () => host.AnchorFor(tabId),
                        tabId => host.SyncPortsFor(tabId),
                        tabId => () => worker.ManualSecret(tabId),
                        ui);
                    reconnect.Reconnected += rebinder.OnReconnected;
                }
            }

            if (registry.TryGet() is { } currentHost) BindHost(currentHost);
            registry.HostAttached += BindHost;
            return gateway;
        });

        MauiApp app = builder.Build();
        Services = app.Services;
        return app;
    }

    private static IBackgroundGuard CreateBackgroundGuard()
    {
#if IOS
        return new IosBackgroundGuard();
#else
        return new DefaultBackgroundGuard();
#endif
    }

    private static ServerProfile? FindServer(
        WorkspaceComposition composition, TerminalTabHost host, string tabId)
    {
        if (host.Tabs.Find(tabId) is not { } tab) return null;
        return composition.LoadWorkspace().Servers.FirstOrDefault(server => server.Id == tab.ServerId);
    }

    private sealed class DeferredReconnectWorker(IServiceProvider services) : IReconnectWorker
    {
        public Task<ReconnectAttempt> TryReconnectAsync(string tabId, CancellationToken cancellationToken)
        {
            if (WorkspaceCompositionHolder.TryGet() is null ||
                services.GetRequiredService<TerminalHostRegistry>().TryGet() is null)
            {
                return Task.FromResult(ReconnectAttempt.NeedsCredentials("工作区尚未解锁。"));
            }
            return services.GetRequiredService<ReconnectWorkerAdapter>().TryReconnectAsync(tabId, cancellationToken);
        }
    }

    private sealed class DeferredCredentialBoundary(
        Func<string, ServerProfile?> servers,
        Func<ReconnectWorkerAdapter?> tryWorker) : ICredentialBoundary
    {
        public bool CanReconnectWithoutPrompt(string tabId)
        {
            WorkspaceComposition? comp = WorkspaceCompositionHolder.TryGet();
            ServerProfile? server = servers(tabId);
            if (comp is null || server is null) return false;
            if (server.Authentication == AuthenticationKind.PrivateKey && server.ManagedKeyId is not null) return true;
            string? manual = tryWorker()?.ManualSecret(tabId);
            if (!string.IsNullOrEmpty(manual)) return true;
            if (server.Authentication == AuthenticationKind.PrivateKey) return true;
            return !string.IsNullOrEmpty(comp.Credentials.Read(server));
        }

        public void ClearInMemorySecrets() => tryWorker()?.ClearManualSecrets();
    }
}
