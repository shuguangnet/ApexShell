// src/MobileSecurity/Interaction/TerminalViewPool.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>一次池应用的结果。宿主要据此做三件事：释放平台容器、连/重建 controller、刷新可见性。</summary>
public sealed record TerminalPoolApplyResult(
    IReadOnlyList<string> Keep,
    IReadOnlyList<string> Evicted,
    IReadOnlyList<string> Created,
    IReadOnlyList<string> Reused);

/// <summary>
/// 有界保活池的**执行器**（T5 §3.7 只给了伪代码，这里落地）。
/// <para>
/// 职责：<c>policy.Decide</c> → 驱逐（Detach + DisposeAsync）→ 创建（<see cref="ITerminalViewFactory"/>）
/// → 代数校验。**不**碰 SSH 会话、**不**碰 UI 布局（宿主的 <c>MauiTerminalViewFactory</c> 负责）。
/// </para>
/// <para>
/// 并发：所有 `ApplyAsync`/`DiscardAsync` 串行化（`SemaphoreSlim`），因为创建视图要 await；
/// 两个并发的切标签请求若交错执行，会产生"刚创建就被另一轮驱逐"的抖动。
/// </para>
/// </summary>
public sealed class TerminalViewPool : IAsyncDisposable
{
    private readonly TerminalViewPoolPolicy policy;
    private readonly ITerminalViewFactory factory;
    private readonly Dictionary<string, ITerminalView> live = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> generations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;

    public TerminalViewPool(TerminalViewPoolPolicy policy, ITerminalViewFactory factory)
    {
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public int MaxLiveViews => policy.MaxLiveViews;

    public int LiveCount { get { lock (live) return live.Count; } }

    public IReadOnlyList<string> LiveTabs { get { lock (live) return live.Keys.ToArray(); } }

    public bool TryGet(string tabId, out ITerminalView? view)
    {
        ArgumentException.ThrowIfNullOrEmpty(tabId);
        lock (live) return live.TryGetValue(tabId, out view);
    }

    /// <summary>当前 live 视图的代数（0 = 从未创建）。驱逐后仍保留，用于断言"重建必须递增"。</summary>
    public int GenerationOf(string tabId)
    {
        ArgumentException.ThrowIfNullOrEmpty(tabId);
        lock (live) return generations.TryGetValue(tabId, out int value) ? value : 0;
    }

    /// <summary>
    /// 应用一次"标签顺序 + 活跃标签"的决策。
    /// <para>
    /// 创建失败的处理：**已成功的创建保留**（下次 Apply 会重用），异常向上抛给宿主
    /// → 宿主把该标签置为 Failed 并提示，而不是让整个标签栏不可用。
    /// </para>
    /// </summary>
    public async Task<TerminalPoolApplyResult> ApplyAsync(
        IReadOnlyList<string> orderedTabs,
        string activeTab,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(orderedTabs);
        ArgumentException.ThrowIfNullOrEmpty(activeTab);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            TerminalPoolDecision decision = policy.Decide(orderedTabs, activeTab, LiveTabs);

            var evicted = new List<string>();
            foreach (string tabId in decision.Evict)
            {
                ITerminalView? view;
                lock (live) live.Remove(tabId, out view);
                if (view is null) continue;
                view.Detach();
                await view.DisposeAsync().ConfigureAwait(false);
                evicted.Add(tabId);
            }

            var created = new List<string>();
            foreach (string tabId in decision.Create)
            {
                ITerminalView view = await factory.CreateAsync(tabId, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("终端视图工厂返回了 null。");
                if (!string.Equals(view.Id, tabId, StringComparison.Ordinal))
                {
                    await view.DisposeAsync().ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"终端视图工厂返回的 Id 与请求不一致（请求 {tabId}，实际 {view.Id}）。");
                }
                int previous = GenerationOf(tabId);
                if (view.Generation <= previous)
                {
                    await view.DisposeAsync().ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"终端视图代数必须递增（{tabId} 期望 > {previous}，实际 {view.Generation}）。");
                }
                lock (live)
                {
                    live[tabId] = view;
                    generations[tabId] = view.Generation;
                }
                created.Add(tabId);
            }

            var reused = new List<string>();
            foreach (string tabId in decision.Keep)
            {
                if (created.Contains(tabId, StringComparer.Ordinal)) continue;
                if (IsLive(tabId)) reused.Add(tabId);
            }
            return new TerminalPoolApplyResult(decision.Keep, evicted, created, reused);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>关闭标签：释放视图并**清除代数**（下次同 id 从 1 重新开始）。</summary>
    public async Task<bool> DiscardAsync(string tabId, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(tabId);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ITerminalView? view;
            lock (live)
            {
                live.Remove(tabId, out view);
                generations.Remove(tabId);
            }
            if (view is null) return false;
            view.Detach();
            await view.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsLive(string tabId)
    {
        lock (live) return live.ContainsKey(tabId);
    }

    public async ValueTask DisposeAsync()
    {
        ITerminalView[] views;
        lock (live)
        {
            if (disposed) return;
            disposed = true;
            views = live.Values.ToArray();
            live.Clear();
            generations.Clear();
        }
        foreach (ITerminalView view in views)
        {
            view.Detach();
            try
            {
                await view.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException)
            {
                // 单个视图释放失败不能阻止其余视图释放（否则页面关闭时泄漏 WebView）。
            }
        }
        gate.Dispose();
    }
}
