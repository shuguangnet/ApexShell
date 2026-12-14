using ApexShell.Mobile.Platform;
using ApexShell.Mobile.Platform.Security;
using ApexShell.Mobile.Security;
using Microsoft.Extensions.DependencyInjection;

namespace ApexShell.Mobile;

public partial class MainPage : ContentPage
{
    private bool attached;

    public MainPage()
    {
        InitializeComponent();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        TryAttachTerminalHost();
    }

    internal void TryAttachTerminalHost()
    {
        if (attached) return;
        WorkspaceComposition? composition = WorkspaceCompositionHolder.TryGet();
        IServiceProvider? services = MauiProgram.Services;
        if (composition is null || services is null)
        {
            StatusLabel.Text = MobileStrings.T("请先解锁或创建工作区。");
            return;
        }

        var registry = services.GetRequiredService<TerminalHostRegistry>();
        TerminalTabHost host = registry.TryGet() ?? BuildHost(services, composition, registry);
        Terminal.Attach(host);
        attached = true;
        StatusLabel.IsVisible = false;
    }

    private TerminalTabHost BuildHost(
        IServiceProvider services,
        WorkspaceComposition composition,
        TerminalHostRegistry registry)
    {
        var tabs = services.GetRequiredService<TerminalTabController>();
        var policy = services.GetRequiredService<TerminalViewPoolPolicy>();
        var clipboard = services.GetRequiredService<ITerminalClipboard>();
        var library = services.GetRequiredService<ITerminalCommandLibrary>();

        var factory = new MauiTerminalViewFactory(
            Terminal.HostContainer,
            _ => new HybridWebView { HybridRoot = "wwwroot", DefaultFile = "index.html" },
            tabId => string.Equals(tabs.ActiveId, tabId, StringComparison.Ordinal));
        var pool = new TerminalViewPool(policy, factory);
        var uiHost = new MauiTerminalUiHost(this, () => Navigation.ModalStack.LastOrDefault() ?? this);

        var host = new TerminalTabHost(
            tabs,
            pool,
            factory,
            clipboard,
            uiHost,
            library,
            composition,
            server => new TerminalConnectionRequest(
                server,
                composition.Credentials.Read(server) ?? string.Empty,
                RememberSecret: false,
                composition.LoadWorkspace()));
        registry.Set(host);
        return host;
    }
}
