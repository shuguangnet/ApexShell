// src/Mobile/Platform/Terminal/TerminalViewPool.cs（T6 实现，T5 只给流程）
internal sealed class TerminalViewPool
{
    private readonly TerminalViewPoolPolicy policy = new(maxLiveViews: 2);
    private readonly Dictionary<string, ITerminalView> live = new(StringComparer.Ordinal);

    internal async Task ApplyAsync(IReadOnlyList<string> orderedTabs, string activeTab,
        Func<string, CancellationToken, Task<ITerminalView>> create, CancellationToken token)
    {
        TerminalPoolDecision decision = policy.Decide(orderedTabs, activeTab, live.Keys.ToArray());
        foreach (string tab in decision.Evict)
        {
            ITerminalView view = live[tab];
            live.Remove(tab);
            view.Detach();
            await view.DisposeAsync();
        }
        foreach (string tab in decision.Create)
            live[tab] = await create(tab, token);
        // 可见性由 controller 决定（活跃=true，其余=false）。见 §3.3。
    }
}
