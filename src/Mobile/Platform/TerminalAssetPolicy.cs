namespace ApexShell.Mobile.Platform;

// 导航白名单挂接点（T2 只占位，不接线）。
// 目的：对齐桌面 TerminalResources 的收紧策略——桌面用 WebResourceRequested 白名单 + 404/403，
// 移动端 HybridWebView 没有等价的公开资源过滤 API，只能在 handler 层拦截导航。
// 待实测核对项 M3：handler 的 PlatformView 类型与原生回调名。
//   Android: HybridWebViewHandler.PlatformView as Android.Webkit.WebView
//            -> SetWebViewClient(WebViewClient.ShouldOverrideUrlLoading)
//   iOS    : HybridWebViewHandler.PlatformView as WebKit.WKWebView
//            -> NavigationDelegate (WKNavigationDelegate.DecidePolicy)
// 白名单口径（与桌面一致）：仅允许 HybridRoot 内的相对路径；任何 http/https/file 外部导航一律取消。
internal static class TerminalAssetPolicy
{
    internal const string AllowedRoot = "wwwroot";
}
