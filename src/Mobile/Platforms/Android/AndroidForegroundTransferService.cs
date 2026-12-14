// src/Mobile/Platforms/Android/AndroidForegroundTransferService.cs（新增，替换 T8 的 AndroidTransferKeepAlive.cs，见 §4.5）
#if ANDROID
using Android.Content;
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// T8 预留的 <see cref="ITransferKeepAlive"/> 的**真实现**：把
/// <c>SftpTransferQueue</c> 的 Begin/End 转成 Android 前台服务。
/// <para>
/// <b>T8 的队列代码一行不改</b>：它只依赖接口（T8 §2.7.2 行 1905-1940）。
/// </para>
/// <para>
/// <b>安全降级</b>（任务书要求"通知权限缺失时不崩"）：
/// <list type="bullet">
/// <item>API &lt; 26（无通知渠道）：<see cref="Supported"/> = false → 队列走"切后台即中止"的 iOS 语义；</item>
/// <item>Android 12+ 后台启动受限（<c>ForegroundServiceStartNotAllowedException</c>）：捕获后把本次进程标记为
///       degraded，<see cref="Supported"/> 立即变 false → 与上一条同语义；</item>
/// <item>Android 13+ 无 <c>POST_NOTIFICATIONS</c>：<b>不影响</b> <see cref="Supported"/>。前台服务照常运行，
///       只是通知栏不显示（系统任务管理器仍可见）。不请求权限、不阻塞传输、不崩。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class AndroidForegroundTransferService : ITransferKeepAlive
{
    private readonly Func<int> inflight;

    /// <param name="inflight">当前传输数（生产传 <c>() =&gt; host.PendingTransferCount</c>）；仅用于日志与空转保护。</param>
    internal AndroidForegroundTransferService(Func<int>? inflight = null) =>
        this.inflight = inflight ?? static () => 0;

    /// <summary>API 26+ 且未被降级。</summary>
    public bool Supported =>
        OperatingSystem.IsAndroidVersionAtLeast(26) && !AndroidTransferServiceBridge.IsDegraded;

    public Task BeginAsync(string title, int itemCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Supported) return Task.CompletedTask;

        try
        {
            // 先登记快照再启动服务：服务可能立刻在主线程 OnStartCommand 里读取。
            AndroidTransferServiceBridge.Publish(title, itemCount > 0 ? itemCount : inflight());
            Context context = Platform.AppContext;
            context.StartForegroundService(new Intent(context, typeof(ApexTransferService)));
        }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException or ObjectDisposedException)
        {
            // 包含 Android 12+ 的 ForegroundServiceStartNotAllowedException（Java 异常的子类）。
            AndroidTransferServiceBridge.MarkDegraded();
            AndroidTransferServiceBridge.Clear();
        }
        return Task.CompletedTask;
    }

    public Task EndAsync(CancellationToken cancellationToken)
    {
        try
        {
            AndroidTransferServiceBridge.Clear();
            Context context = Platform.AppContext;
            context.StopService(new Intent(context, typeof(ApexTransferService)));
        }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException or ObjectDisposedException) { }
        return Task.CompletedTask;
    }
}
#endif
