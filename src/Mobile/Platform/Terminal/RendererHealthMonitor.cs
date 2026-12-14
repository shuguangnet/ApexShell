// src/Mobile/Platform/Terminal/RendererHealthMonitor.cs（新增）
using ApexShell.Mobile.Security;
using Microsoft.Maui.Controls;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 渲染进程健康监视。三平台实现用条件编译分部方法，未实现的平台是空操作。
/// <para>
/// 触发时**不**在这里重建视图：只上报"这个标签的 WebView 坏了"，
/// 由 <see cref="TerminalTabHost.RebuildAsync"/> 统一执行"池驱逐 → 新建 → 回放"。
/// </para>
/// </summary>
internal static partial class RendererHealthMonitor
{
    /// <summary>是否启用"渲染进程崩溃回调"（默认关闭，见 §3.6 的 L2b）。</summary>
    internal static bool EnableCrashCallback { get; set; }

    internal static void Attach(string tabId, HybridWebView webView, Action<string> onTerminated)
    {
        ArgumentNullException.ThrowIfNull(webView);
        ArgumentNullException.ThrowIfNull(onTerminated);
        AttachPlatform(tabId, webView, onTerminated);
    }

    static partial void AttachPlatform(string tabId, HybridWebView webView, Action<string> onTerminated);
}

#if ANDROID
internal static partial class RendererHealthMonitor
{
    static partial void AttachPlatform(string tabId, HybridWebView webView, Action<string> onTerminated)
    {
        if (webView.Handler?.PlatformView is not Android.Webkit.WebView native) return;

        // L2a：API 29+ 的渲染进程回调（只针对渲染进程，不碰 WebViewClient）。
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var executor = Java.Util.Concurrent.Executors.NewSingleThreadExecutor()!;
            native.SetWebViewRenderProcessClient(executor, new RenderProcessHealthClient(tabId, onTerminated));
        }

        // L2b：崩溃回调（默认关闭）。
        if (!EnableCrashCallback) return;
        if (native.GetWebViewClient() is not { } existing) return;
        native.SetWebViewClient(new RendererHealthWebViewClient(existing, tabId, onTerminated));
    }

    private sealed class RenderProcessHealthClient(string tabId, Action<string> onTerminated)
        : Android.Webkit.WebViewRenderProcessClient
    {
        public override void OnRenderProcessUnresponsive(Android.Webkit.WebView? view,
            Android.Webkit.WebViewRenderProcess? renderProcess) => onTerminated(tabId);

        public override void OnRenderProcessResponsive(Android.Webkit.WebView? view,
            Android.Webkit.WebViewRenderProcess? renderProcess) { }
    }

    /// <summary>
    /// 只覆写崩溃回调并把其余关键回调转给原 client 的最小包装。
    /// **默认不启用**：MAUI 的 HybridWebView 依赖它自己的 client 完成页面加载与消息注入。
    /// </summary>
    private sealed class RendererHealthWebViewClient(
        Android.Webkit.WebViewClient inner, string tabId, Action<string> onTerminated)
        : Android.Webkit.WebViewClient
    {
        public override bool OnRenderProcessGone(Android.Webkit.WebView? view,
            Android.Webkit.RenderProcessGoneDetail? detail)
        {
            onTerminated(tabId);
            return true;   // true = 已处理，App 不跟着崩溃
        }

        public override bool ShouldOverrideUrlLoading(Android.Webkit.WebView? view,
            Android.Webkit.IWebResourceRequest? request) => inner.ShouldOverrideUrlLoading(view, request);

        public override void OnPageFinished(Android.Webkit.WebView? view, string? url) =>
            inner.OnPageFinished(view, url);

        public override Android.Webkit.WebResourceResponse? ShouldInterceptRequest(
            Android.Webkit.WebView? view, Android.Webkit.IWebResourceRequest? request) =>
            inner.ShouldInterceptRequest(view, request);
    }
}
#endif

#if IOS
internal static partial class RendererHealthMonitor
{
    static partial void AttachPlatform(string tabId, HybridWebView webView, Action<string> onTerminated)
    {
        // iOS 的 WebContent 进程终止只有 WKNavigationDelegate.WebViewWebContentProcessDidTerminate 一个信号，
        // 而 MAUI 的 HybridWebView 持有该 delegate。替换会破坏页面加载（T2 §4.7 的 M3）。
        // 因此这里不安装回调，只登记"该标签需要生命周期校验"，由 TerminalTabHost.OnResumeAsync 兜底。
        _ = tabId;
        _ = webView;
        _ = onTerminated;
    }
}
#endif

#if !ANDROID && !IOS
internal static partial class RendererHealthMonitor
{
    static partial void AttachPlatform(string tabId, HybridWebView webView, Action<string> onTerminated)
    {
        // 单元测试/设计期：无平台回调。
        _ = tabId; _ = webView; _ = onTerminated;
    }
}
#endif
