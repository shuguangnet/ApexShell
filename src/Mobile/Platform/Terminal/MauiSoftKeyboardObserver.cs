// src/Mobile/Platform/Terminal/MauiSoftKeyboardObserver.cs（新增）
using Microsoft.Maui.ApplicationModel;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 软键盘高度观察器（Android/iOS 分部实现）。
/// <para>
/// 只上报**高度**，不做布局决策（决策在 <see cref="ApexShell.Mobile.Security.SoftKeyboardPolicy"/>，可单测）。
/// 高度单位是 MAUI 的 DIP，与 <c>Grid</c> 的尺寸单位一致。
/// </para>
/// <para>
/// Android：<c>ViewTreeObserver.GlobalLayout</c> + <c>WindowInsets.Type.Ime()</c>（API 30+；更低版本返回 0）。
/// iOS：<c>UIKeyboard.Notifications.ObserveWillChangeFrame</c>（键盘动画的每一帧都会回调）。
/// </para>
/// </summary>
internal sealed partial class MauiSoftKeyboardObserver : IDisposable
{
    private readonly Action<double> onHeight;
    private IDisposable? subscription;
    private bool disposed;

    internal MauiSoftKeyboardObserver(Action<double> onHeight)
    {
        this.onHeight = onHeight ?? throw new ArgumentNullException(nameof(onHeight));
        Subscribe();
    }

    partial void Subscribe();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        subscription?.Dispose();
        subscription = null;
        Unsubscribe();
    }

    partial void Unsubscribe();
}

#if ANDROID
internal sealed partial class MauiSoftKeyboardObserver
{
    private Android.Views.View? decor;

    partial void Subscribe()
    {
        if (Platform.CurrentActivity?.Window?.DecorView is not { } view) return;
        decor = view;
        view.ViewTreeObserver.GlobalLayout += OnGlobalLayout;
        OnGlobalLayout(view, EventArgs.Empty);
    }

    partial void Unsubscribe()
    {
        if (decor?.ViewTreeObserver is { IsAlive: true } observer) observer.GlobalLayout -= OnGlobalLayout;
        decor = null;
    }

    private void OnGlobalLayout(object? sender, EventArgs e) => onHeight(MeasureIme(decor));

    /// <summary>API 30+ 的窗口 IME 内边距（DIP）。更低版本返回 0，由 M-T6-K2 的兜底处理。</summary>
    private static double MeasureIme(Android.Views.View? view)
    {
        if (view is null || !OperatingSystem.IsAndroidVersionAtLeast(30)) return 0;
        Android.Graphics.Insets? insets = view.RootWindowInsets?.GetInsets(Android.Views.WindowInsets.Type.Ime());
        if (insets is null) return 0;
        float density = view.Resources?.DisplayMetrics?.Density ?? 1f;
        return density <= 0 ? 0 : insets.Value.Bottom / density;
    }
}
#endif

#if IOS
internal sealed partial class MauiSoftKeyboardObserver
{
    partial void Subscribe()
    {
        subscription = UIKit.UIKeyboard.Notifications.ObserveWillChangeFrame((_, e) =>
        {
            CoreGraphics.CGRect frame = UIKit.UIKeyboard.FrameEndFromNotification(e.Notification);
            // UIScreen.MainScreen 在 iOS 26 起被标记废弃；若编译器警告，改用
            // UIApplication.SharedApplication?.KeyWindow?.Screen?.Bounds.Height（同一语义）。
            double screenHeight = UIKit.UIScreen.MainScreen.Bounds.Height;
            double height = Math.Max(0, screenHeight - frame.Y);
            onHeight(height);
        });
    }

    partial void Unsubscribe() { }
}
#endif

#if !ANDROID && !IOS
internal sealed partial class MauiSoftKeyboardObserver
{
    partial void Subscribe() { }
    partial void Unsubscribe() { }
}
#endif
