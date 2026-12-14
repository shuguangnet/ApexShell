// src/MobileSecurity/Terminal/TerminalViewPoolPolicy.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>一次池决策的结果（三个集合互斥，合起来覆盖"当前所有标签"与"当前所有活视图"）。</summary>
public sealed record TerminalPoolDecision(
    IReadOnlyList<string> Keep,
    IReadOnlyList<string> Evict,
    IReadOnlyList<string> Create)
{
    public static TerminalPoolDecision Empty { get; } =
        new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>
/// 有界保活策略：**活跃标签 + 它的下一个邻居**（没有下一个则前一个），上限 <see cref="MaxLiveViews"/>。
/// <para>
/// 为什么不只保留活跃标签：WebView 冷启动（加载 xterm + 字体度量 + ready）实测在移动端是
/// 200–600ms，切相邻标签时预热的收益最大；为什么不保留全部：每个 WebView 的 DOM + scrollback
/// 在低端 Android 上是 40–80MB（SwiftShader/WebView 堆），T1 已定为"最多 2 个"。
/// </para>
/// <para>
/// 输入是 T6 的标签顺序（用户可见顺序）与活跃标签 id；输出是纯数据。
/// 不在本类里创建/销毁任何对象。
/// </para>
/// </summary>
public sealed class TerminalViewPoolPolicy
{
    public TerminalViewPoolPolicy(int maxLiveViews = 2)
    {
        if (maxLiveViews is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maxLiveViews), maxLiveViews, "活跃视图上限必须在 1 到 8 之间。");
        MaxLiveViews = maxLiveViews;
    }

    public int MaxLiveViews { get; }

    /// <summary>
    /// 计算决策。<paramref name="orderedTabs"/> 是标签顺序，<paramref name="activeTab"/> 是前台标签，
    /// <paramref name="liveTabs"/> 是当前已实例化的视图。
    /// <para>
    /// 活跃标签不在 <paramref name="orderedTabs"/> 里（标签刚被关闭/拖出）：全部回收，不创建。
    /// </para>
    /// </summary>
    public TerminalPoolDecision Decide(
        IReadOnlyList<string> orderedTabs,
        string activeTab,
        IReadOnlyCollection<string> liveTabs)
    {
        ArgumentNullException.ThrowIfNull(orderedTabs);
        ArgumentNullException.ThrowIfNull(liveTabs);
        if (orderedTabs.Count == 0)
            return new TerminalPoolDecision(Array.Empty<string>(), liveTabs.ToArray(), Array.Empty<string>());

        int activeIndex = -1;
        for (int index = 0; index < orderedTabs.Count; index++)
        {
            if (string.Equals(orderedTabs[index], activeTab, StringComparison.Ordinal))
            {
                activeIndex = index;
                break;
            }
        }
        if (activeIndex < 0)
            return new TerminalPoolDecision(Array.Empty<string>(), liveTabs.ToArray(), Array.Empty<string>());

        var keep = new List<string>(MaxLiveViews) { orderedTabs[activeIndex] };
        // 先预热"下一个"，再"上一个"（用户切标签的惯性是向右）。
        for (int offset = 1; keep.Count < MaxLiveViews; offset++)
        {
            bool added = false;
            int next = activeIndex + offset;
            if (next < orderedTabs.Count && !keep.Contains(orderedTabs[next], StringComparer.Ordinal))
            {
                keep.Add(orderedTabs[next]);
                added = true;
            }
            if (keep.Count >= MaxLiveViews) break;
            int previous = activeIndex - offset;
            if (previous >= 0 && !keep.Contains(orderedTabs[previous], StringComparer.Ordinal))
            {
                keep.Add(orderedTabs[previous]);
                added = true;
            }
            if (!added) break;   // 两侧都到头了。
        }

        string[] evict = liveTabs.Where(tab => !keep.Contains(tab, StringComparer.Ordinal)).ToArray();
        string[] create = keep.Where(tab => !liveTabs.Contains(tab, StringComparer.Ordinal)).ToArray();
        return new TerminalPoolDecision(keep, evict, create);
    }
}
