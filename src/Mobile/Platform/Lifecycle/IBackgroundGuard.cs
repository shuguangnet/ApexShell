// src/Mobile/Platform/Lifecycle/IBackgroundGuard.cs（新增）
namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// 短时后台收尾窗口。iOS 真实现用 <c>UIApplication.BeginBackgroundTask</c>；
/// Android 与其它平台直通（Android 的保活是前台服务，不需要"短时窗口"）。
/// </summary>
internal interface IBackgroundGuard
{
    bool IsActive { get; }

    /// <summary>
    /// 在短时窗口内执行 <paramref name="work"/>。窗口到期时取消它；
    /// 无论成功/超时/抛异常，都保证释放系统的后台任务标识。
    /// </summary>
    Task RunAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken);
}
