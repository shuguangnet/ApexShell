using ApexShell.Mobile.Platform.Lifecycle;

namespace ApexShell.Mobile;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage()) { Title = "ApexShell" };

        if (MauiProgram.Services?.GetService(typeof(AppLifecycleGateway)) is AppLifecycleGateway gateway)
            gateway.Attach(window);

        return window;
    }

    protected override void OnSleep() =>
        _ = MauiProgram.Services?.GetService(typeof(AppLifecycleGateway)) is AppLifecycleGateway gateway
            ? gateway.Coordinator.EnterBackgroundAsync(CancellationToken.None)
            : Task.CompletedTask;

    protected override void OnResume() =>
        _ = MauiProgram.Services?.GetService(typeof(AppLifecycleGateway)) is AppLifecycleGateway gateway
            ? gateway.Coordinator.EnterForegroundAsync(CancellationToken.None)
            : Task.CompletedTask;
}
