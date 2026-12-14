// src/Mobile/Platforms/Android/AndroidScreenProbe.cs（新增）
#if ANDROID
using Android.Content;
using Android.OS;
using Microsoft.Maui.ApplicationModel;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// 熄屏判定。**不用广播接收器**（Android 14 对动态注册的非系统广播要求显式 flag，
/// 而屏幕开关是系统广播、flag 要求随版本变化）：改为在 <c>Window.Stopped/Resumed</c> 时
/// 读一次 <c>PowerManager.IsInteractive</c>（API 20+）。
/// <para>
/// 语义：<c>Stopped + !IsInteractive</c> ⇒ 熄屏；<c>Stopped + IsInteractive</c> ⇒ 用户按 Home 切后台；
/// <c>Resumed</c> ⇒ 亮屏且在前台。
/// </para>
/// </summary>
internal static class AndroidScreenProbe
{
    internal static bool IsInteractive()
    {
        try
        {
            Context context = Platform.AppContext;
            if (context.GetSystemService(Context.PowerService) is not PowerManager power) return true;
            return power.IsInteractive;
        }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException)
        {
            return true;   // 读不到就当亮屏：宁可不省采样，也不要误判熄屏停掉监控
        }
    }
}
#endif
