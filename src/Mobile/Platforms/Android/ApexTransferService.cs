// src/Mobile/Platforms/Android/ApexTransferService.cs（新增）
#if ANDROID
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// 前台数据同步服务：把"传输中"这个事实登记到系统，使 App 退到后台后进程不被立即回收。
/// <para>
/// <b>它不做任何 I/O</b>：真正的传输在 T8 的 <c>SftpTransferQueue</c> 里，本服务只负责
/// <c>startForeground</c> 生命周期与通知。这样"服务被杀"不会破坏传输状态机（队列会收到取消）。
/// </para>
/// <para>
/// <b>为什么用 <c>[Service]</c> 属性而不是在 AndroidManifest.xml 里写 &lt;service&gt;</b>：
/// .NET for Android 会把属性合并进生成的 manifest；两处都写会产生同名重复节点（合并规则依
/// 顺序而定，易出现 <c>foregroundServiceType</c> 被覆盖）。§4.6 给出"若属性不被支持"的备选 diff。
/// </para>
/// <para>
/// <b>待编译核实（M-T10-1）</b>：<c>ServiceAttribute.ForegroundServiceType</c> 与
/// <c>ForegroundService.TypeDataSync</c> 的绑定名。若编译报错，按 §4.6 的方案 B 改为 manifest 声明。
/// </para>
/// </summary>
[Service(Name = "ApexShell.Mobile.Platform.Lifecycle.ApexTransferService",
         Exported = false,
         ForegroundServiceType = ForegroundService.TypeDataSync)]
internal sealed class ApexTransferService : Service
{
    internal const string ChannelId = "apex.transfer";
    internal const int NotificationId = 4701;

    private NotificationManager? manager;

    public override void OnCreate()
    {
        base.OnCreate();
        try
        {
            manager = GetSystemService(NotificationService) as NotificationManager;
            EnsureChannel(manager);
        }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException)
        {
            // 渠道创建失败不致命：startForeground 仍然可用（只是没有渠道配置）。
            manager = null;
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        // 读进程内快照（不通过 Binder：服务与队列在同一进程，静态桥更简单也更安全）。
        (string title, int count, bool running) = AndroidTransferServiceBridge.Read();
        if (!running || count <= 0)
        {
            StopSelfSafely();
            return StartCommandResult.NotSticky;
        }

        try
        {
            StartForeground(NotificationId, BuildNotification(title, count));
        }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException)
        {
            // Android 12+ 的后台启动限制、或 OEM 的额外限制：退化为不保活。
            AndroidTransferServiceBridge.MarkDegraded();
            StopSelfSafely();
        }

        // NotSticky：进程被杀后不自动重建（重建时队列状态已丢，重建只会显示一个空通知）。
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        try { StopForeground(StopForegroundFlags.Remove); }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException) { }
        AndroidTransferServiceBridge.Clear();
        base.OnDestroy();
    }

    public override IBinder? OnBind(Intent? intent) => null;   // 只 startService，不 bind

    private void StopSelfSafely()
    {
        try { StopSelf(); }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException) { }
    }

    private void EnsureChannel(NotificationManager? target)
    {
        if (target is null || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        // API 26+：渠道只在第一次创建时生效；重复创建是幂等的。
        var channel = new NotificationChannel(ChannelId, "文件传输", NotificationImportance.Low)
        {
            Description = "显示正在进行的 SFTP 传输",
        };
        target.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(string title, int count)
    {
        // 不用 PendingIntent：任务书只要求"显示进度"，点击跳转属可选；少一个 API 面就少一个真机风险。
        Notification.Builder builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);

        builder.SetContentTitle("ApexShell 文件传输");
        builder.SetContentText($"正在传输 {count} 个文件");
        builder.SetSmallIcon(Android.Resource.Drawable.StatSysDownload);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetShowWhen(false);
        if (!string.IsNullOrWhiteSpace(title)) builder.SetSubText(Truncate(title, 40));
        return builder.Build();
    }

    /// <summary>文件名只显示截断后的前缀（不泄露完整路径/用户名）。</summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}

/// <summary>
/// 进程内桥：队列（T8）→ 服务（本文件）。**无 Binder、无静态事件**，只有一把锁 + 三个字段。
/// <para>
/// 线程：<c>BeginAsync</c>/<c>EndAsync</c> 可能在任意线程（泵线程），<c>OnStartCommand</c> 在主线程；
/// 读写都过锁，且锁内不做 I/O、不调用 Android API。
/// </para>
/// </summary>
internal static class AndroidTransferServiceBridge
{
    private static readonly object Gate = new();
    private static string title = string.Empty;
    private static int count;
    private static bool running;
    private static bool degraded;

    internal static void Publish(string? value, int itemCount)
    {
        lock (Gate)
        {
            title = value ?? string.Empty;
            count = itemCount < 0 ? 0 : itemCount;
            running = count > 0;
        }
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            title = string.Empty;
            count = 0;
            running = false;
        }
    }

    internal static void MarkDegraded() { lock (Gate) degraded = true; }

    internal static bool IsDegraded { get { lock (Gate) return degraded; } }

    internal static (string Title, int Count, bool Running) Read()
    {
        lock (Gate) return (title, count, running);
    }
}
#endif
