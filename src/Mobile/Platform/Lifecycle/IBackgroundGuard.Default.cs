// src/Mobile/Platform/Lifecycle/IBackgroundGuard.Default.cs（新增，非 iOS 平台直通）
#if !IOS
namespace ApexShell.Mobile.Platform.Lifecycle;

internal sealed class DefaultBackgroundGuard : IBackgroundGuard
{
    public bool IsActive => false;

    public Task RunAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken) =>
        work(cancellationToken);
}
#endif
