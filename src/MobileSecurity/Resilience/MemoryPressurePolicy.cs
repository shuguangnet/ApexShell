// src/MobileSecurity/Resilience/MemoryPressurePolicy.cs（新增）
namespace ApexShell.Mobile.Security.Resilience;

/// <summary>内存压力级别（与平台枚举解耦）。</summary>
public enum MemoryPressureLevel
{
    Normal = 0,
    Moderate = 1,
    Critical = 2,
}

/// <summary>
/// Android <c>TrimMemory</c> 级别名 → <see cref="MemoryPressureLevel"/> 的**纯字符串**映射。
/// <para>
/// 为什么传字符串：<c>Android.Content.TrimMemory</c> 是平台枚举，纯托管层不能引用；
/// 平台层（§2.5）把 <c>level.ToString()</c> 传进来即可。映射本身可被单测覆盖，
/// 不把"Android 的常量名"变成不可测的 if-else。
/// </para>
/// <para>
/// 映射依据（任务书要求）：<c>RunningLow</c> / <c>UiHidden</c> → Moderate；
/// <c>RunningCritical</c> / <c>Complete</c> → Critical；其余（<c>RunningModerate</c>、
/// <c>Background</c>、<c>Moderate</c>、<c>Unknown</c>…）→ Normal（不主动驱逐，避免抖动）。
/// </para>
/// </summary>
public static class MemoryPressureMap
{
    public static MemoryPressureLevel FromAndroidTrimLevel(string? levelName) => levelName switch
    {
        "RunningLow" or "UiHidden" => MemoryPressureLevel.Moderate,
        "RunningCritical" or "Complete" => MemoryPressureLevel.Critical,
        _ => MemoryPressureLevel.Normal,
    };

    public static string Describe(MemoryPressureLevel level) => level switch
    {
        MemoryPressureLevel.Moderate => "系统内存紧张，已释放后台标签的终端页面（历史保留）。",
        MemoryPressureLevel.Critical => "系统内存严重不足，已释放后台标签的终端页面并收缩历史缓冲。",
        _ => "系统内存正常。",
    };
}

/// <summary>
/// 一次驱逐决策（纯数据，可在任意线程算、在 UI 线程执行）。
/// <para>
/// <see cref="EvictViews"/> 只包含**非激活**标签：活跃标签的 WebView 是用户正在看的东西，
/// 驱逐它等于把当前屏幕变成白屏，比 OOM 更糟（低内存时 Android 会先杀后台进程）。
/// </para>
/// </summary>
public sealed record MemoryPressureDecision(
    MemoryPressureLevel Level,
    IReadOnlyList<string> EvictViews,
    IReadOnlyDictionary<string, int> HistoryBudgetBytes)
{
    private static readonly IReadOnlyDictionary<string, int> EmptyBudgets =
        new Dictionary<string, int>(StringComparer.Ordinal);

    public static MemoryPressureDecision None { get; } =
        new(MemoryPressureLevel.Normal, Array.Empty<string>(), EmptyBudgets);

    public bool IsEmpty => EvictViews.Count == 0 && HistoryBudgetBytes.Count == 0;
}

/// <summary>
/// "收到内存警告时做什么"的唯一决策点（纯托管、可单测）。
/// <para>
/// 两级策略（任务书要求）：
/// <list type="number">
/// <item><b>Moderate</b>：驱逐所有**非激活**标签的 WebView（T6 的 <c>EvictViewAsync</c>），
///       <b>不动历史缓冲</b> —— 回来后仍能回放最近 512KB，用户几乎无感。</item>
/// <item><b>Critical</b>：在 Moderate 基础上，把所有非激活标签的历史缓冲收缩到
///       <see cref="SessionMemoryBudget.CriticalBackgroundHistoryBytes"/>（128KB），
///       用 T5 的 <c>TerminalHistoryBuffer.TrimTo</c>（§4.2 增量）按段淘汰最旧内容，
///       保留"最近回放"而不是清零。</item>
/// </list>
/// </para>
/// </summary>
public sealed class MemoryPressurePolicy(SessionMemoryBudget? budget = null)
{
    private readonly SessionMemoryBudget budget = budget ?? new SessionMemoryBudget();

    public SessionMemoryBudget Budget => budget;

    public MemoryPressureDecision Decide(
        MemoryPressureLevel level,
        string? activeTabId,
        IReadOnlyList<string> tabs,
        IReadOnlyCollection<string> liveViews)
    {
        ArgumentNullException.ThrowIfNull(tabs);
        ArgumentNullException.ThrowIfNull(liveViews);
        if (level == MemoryPressureLevel.Normal || tabs.Count == 0) return MemoryPressureDecision.None;

        // 顺序按 liveViews 的枚举顺序：测试可确定性断言（HashSet 会乱序，这里要求调用方传有序数组）。
        var evict = new List<string>(liveViews.Count);
        foreach (string tabId in liveViews)
        {
            if (string.Equals(tabId, activeTabId, StringComparison.Ordinal)) continue;
            evict.Add(tabId);
        }

        var history = new Dictionary<string, int>(StringComparer.Ordinal);
        if (level == MemoryPressureLevel.Critical)
        {
            int target = Math.Max(SessionMemoryBudget.MinHistoryBytes, budget.CriticalBackgroundHistory);
            target = Math.Min(target, SessionMemoryBudget.MaxHistoryBytes);
            foreach (string tabId in tabs)
            {
                if (string.Equals(tabId, activeTabId, StringComparison.Ordinal)) continue;
                history[tabId] = target;
            }
        }

        return new MemoryPressureDecision(level, evict, history);
    }
}
