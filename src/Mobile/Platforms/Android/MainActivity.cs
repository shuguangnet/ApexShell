using Android.App;
using Android.Content;
using Android.Content.PM;
using ApexShell.Mobile.Platform.Lifecycle;
using ApexShell.Mobile.Security.Resilience;

namespace ApexShell.Mobile;

// 配置变更不重建 Activity，避免旋转屏幕时 HybridWebView 被销毁导致终端会话断开。
[Activity(Theme = "@style/Maui.SplashTheme",
          MainLauncher = true,
          LaunchMode = LaunchMode.SingleTop,
          ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation |
                                 ConfigChanges.UiMode | ConfigChanges.ScreenLayout |
                                 ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        MemoryPressureGateway.Report(MemoryPressureMap.FromAndroidTrimLevel(level.ToString()));
    }
}
