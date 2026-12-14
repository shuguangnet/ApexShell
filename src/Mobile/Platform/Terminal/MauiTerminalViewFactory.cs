// src/Mobile/Platform/Terminal/MauiTerminalViewFactory.cs（新增）
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// T5 <see cref="ITerminalViewFactory"/> 的 MAUI 实现。
/// <para>
/// 每个标签一个 <see cref="HybridWebView"/>，创建后立即加入宿主的容器（<see cref="Layout"/>）。
/// 代数由本类维护（**不是**由池维护）：同一个 tabId 每次创建都 +1，即使中间驱逐了 5 次。
/// </para>
/// <para>
/// 线程：<see cref="HybridWebView"/> 的创建与加入布局必须在主线程；本类用
/// <see cref="MainThread.InvokeOnMainThreadAsync(Func{Task})"/> 把整个过程搬到主线程并等待完成，
/// 从而保证 <see cref="ITerminalViewFactory.CreateAsync"/> 返回时视图已经在布局树里。
/// </para>
/// </summary>
internal sealed class MauiTerminalViewFactory : ITerminalViewFactory
{
    private readonly Layout container;
    private readonly Func<string, HybridWebView> createWebView;
    private readonly Func<string, bool> isVisible;
    private readonly Action<string, HybridWebView>? attachHealthMonitor;
    private readonly Dictionary<string, int> generations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HybridWebView> webViews = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);

    internal MauiTerminalViewFactory(
        Layout container,
        Func<string, HybridWebView> createWebView,
        Func<string, bool> isVisible,
        Action<string, HybridWebView>? attachHealthMonitor = null)
    {
        this.container = container ?? throw new ArgumentNullException(nameof(container));
        this.createWebView = createWebView ?? throw new ArgumentNullException(nameof(createWebView));
        this.isVisible = isVisible ?? throw new ArgumentNullException(nameof(isVisible));
        this.attachHealthMonitor = attachHealthMonitor;
    }

    public Task<ITerminalView> CreateAsync(string tabId, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(tabId);
        return MainThread.InvokeOnMainThreadAsync(async () =>
        {
            await gate.WaitAsync(token).ConfigureAwait(true);
            try
            {
                int generation = generations.TryGetValue(tabId, out int previous) ? previous + 1 : 1;
                generations[tabId] = generation;

                HybridWebView webView = createWebView(tabId);
                // T2 §3.5：HybridRoot 默认 wwwroot；页面由 T2 的移动专用 index.html 提供。
                webView.IsVisible = true;
                container.Children.Add(webView);
                webViews[tabId] = webView;

                var view = new HybridWebViewTerminalView(webView, tabId, generation, () => isVisible(tabId));
                attachHealthMonitor?.Invoke(tabId, webView);
                return (ITerminalView)view;
            }
            finally
            {
                gate.Release();
            }
        });
    }

    /// <summary>驱逐后由宿主调用：把 WebView 从布局树移除（池已经 Dispose 了 ITerminalView）。</summary>
    internal Task ReleaseAsync(string tabId)
    {
        return MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (!webViews.Remove(tabId, out HybridWebView? webView)) return;
            container.Children.Remove(webView);
            // HybridWebView 的 handler 会在移除后由 MAUI 断开；这里不主动 Dispose（避免与 Dispatcher 冲突）。
        });
    }

    /// <summary>可见性：活跃标签 true，预热标签 false（不可见 = 不接收触摸，也不抢焦点）。</summary>
    internal Task SetVisibleAsync(string tabId, bool visible)
    {
        return MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (webViews.TryGetValue(tabId, out HybridWebView? webView)) webView.IsVisible = visible;
        });
    }

    /// <summary>当前是否已经为某个 tabId 创建过视图（代数表里有记录）。</summary>
    internal bool HasHistory(string tabId) => generations.ContainsKey(tabId);
}
