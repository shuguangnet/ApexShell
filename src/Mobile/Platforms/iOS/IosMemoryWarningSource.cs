// src/Mobile/Platforms/iOS/IosMemoryWarningSource.cs（新增）
#if IOS
using ApexShell.Mobile.Security.Resilience;
using Foundation;
using UIKit;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// <c>UIApplication.Notifications.ObserveDidReceiveMemoryWarning</c> → <see cref="MemoryPressureLevel.Critical"/>。
/// <para>
/// iOS 没有 Moderate 档：收到这个通知时系统已经准备杀进程，一律按 Critical 处理（任务书允许
/// "Critical 进一步收缩"，不要求 iOS 区分两级）。
/// </para>
/// <para>
/// <b>待编译核实（M-T10-6）</b>：<c>ObserveDidReceiveMemoryWarning</c> 返回 <see cref="NSObject"/>，
/// 需要 Dispose 才能退订（T6 §3.7 的 <c>ObserveWillChangeFrame</c> 同款用法）。
/// </para>
/// </summary>
internal sealed class IosMemoryWarningSource : IDisposable
{
    private readonly object gate = new();
    private NSObject? token;

    internal void Start(Action<MemoryPressureLevel> onWarning)
    {
        ArgumentNullException.ThrowIfNull(onWarning);
        lock (gate)
        {
            token?.Dispose();
            token = UIApplication.Notifications.ObserveDidReceiveMemoryWarning(
                (_, _) => onWarning(MemoryPressureLevel.Critical));
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            token?.Dispose();
            token = null;
        }
    }
}
#endif
