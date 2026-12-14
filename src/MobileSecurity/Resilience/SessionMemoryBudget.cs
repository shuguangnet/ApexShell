// src/MobileSecurity/Resilience/SessionMemoryBudget.cs（新增）
namespace ApexShell.Mobile.Security.Resilience;

/// <summary>
/// 内存预算。**所有数字都有出处**，不凭感觉：
/// <list type="bullet">
/// <item><c>MaxLiveViews = 2</c>：T5 §3.2 的 <c>TerminalViewPoolPolicy.MaxLiveViews</c> 默认值、T1 §2.4.3 的决定；</item>
/// <item><c>NormalHistoryBytes = 512 * 1024</c>：T5 §1.7 的 <c>TerminalHistoryBuffer.DefaultCapacityBytes</c>；</item>
/// <item><c>CriticalBackgroundHistoryBytes = 128 * 1024</c>：T5 §3.3 的低端机降级档（<c>TerminalHistoryBuffer(128 * 1024)</c>）；</item>
/// <item><c>MinHistoryBytes = 32 * 1024</c>：T5 §1.7 的 <c>MinCapacityBytes</c>（再小就没有回放价值）；</item>
/// <item><c>OutputWindowBytes = 128 * 1024</c>：T5 §1.5 的 <c>TerminalOutputWindow.MaxBytes</c>（**每会话**，实际只有活跃标签在推流）；</item>
/// <item><c>CoreInputQueueCharacters = 1 &lt;&lt; 20</c>：Core 的 <c>TerminalInputQueue.MaxCharacters</c>（<c>TerminalInputQueue.cs:9</c>）。</item>
/// </list>
/// <para>
/// <b>不含</b>：xterm.js 的 scrollback（6000 行，1–3 MB/视图，T5 §3.4 明确"T5 不可控"）与
/// WebView 进程（40–80 MB，真正的 OOM 来源）。本预算只覆盖"我们自己的托管缓冲"。
/// </para>
/// </summary>
public sealed class SessionMemoryBudget
{
    public const int DefaultMaxLiveViews = 2;
    public const int NormalHistoryBytes = 512 * 1024;
    public const int CriticalBackgroundHistoryBytes = 128 * 1024;
    public const int MinHistoryBytes = 32 * 1024;
    public const int MaxHistoryBytes = 4 * 1024 * 1024;
    public const int OutputWindowBytes = 128 * 1024;
    public const int CoreInputQueueCharacters = 1 << 20;

    public SessionMemoryBudget(
        int maxLiveViews = DefaultMaxLiveViews,
        int normalHistoryBytes = NormalHistoryBytes,
        int criticalBackgroundHistoryBytes = CriticalBackgroundHistoryBytes)
    {
        if (maxLiveViews is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maxLiveViews), maxLiveViews, "活跃视图上限必须在 1 到 8 之间。");
        if (normalHistoryBytes is < MinHistoryBytes or > MaxHistoryBytes)
            throw new ArgumentOutOfRangeException(nameof(normalHistoryBytes), normalHistoryBytes,
                $"历史缓冲必须在 {MinHistoryBytes} 到 {MaxHistoryBytes} 字节之间（T5 §1.7）。");
        if (criticalBackgroundHistoryBytes is < MinHistoryBytes or > MaxHistoryBytes)
            throw new ArgumentOutOfRangeException(nameof(criticalBackgroundHistoryBytes), criticalBackgroundHistoryBytes,
                $"历史缓冲下限必须在 {MinHistoryBytes} 到 {MaxHistoryBytes} 字节之间（T5 §1.7）。");
        if (criticalBackgroundHistoryBytes > normalHistoryBytes)
            throw new ArgumentOutOfRangeException(nameof(criticalBackgroundHistoryBytes), criticalBackgroundHistoryBytes,
                "Critical 档必须不大于常规档，否则'收缩'不成立。");

        MaxLiveViews = maxLiveViews;
        NormalHistory = normalHistoryBytes;
        CriticalBackgroundHistory = criticalBackgroundHistoryBytes;
    }

    public int MaxLiveViews { get; }
    public int NormalHistory { get; }
    public int CriticalBackgroundHistory { get; }

    /// <summary>某标签在给定压力下应保留的历史字节数（活跃标签永远保留常规档）。</summary>
    public int HistoryBytesFor(MemoryPressureLevel level, bool activeTab) =>
        level == MemoryPressureLevel.Critical && !activeTab ? CriticalBackgroundHistory : NormalHistory;

    /// <summary>
    /// 托管缓冲的整机估算（不含 xterm/WebView）。用于"预算是否被击穿"的断言与日志，
    /// 不用于任何驱逐决策（决策只看 <see cref="MemoryPressureLevel"/>）。
    /// </summary>
    public long EstimateManagedFootprintBytes(int tabCount, int liveViews, MemoryPressureLevel level)
    {
        if (tabCount < 0) throw new ArgumentOutOfRangeException(nameof(tabCount), tabCount, "标签数不能为负。");
        if (liveViews < 0 || liveViews > MaxLiveViews)
            throw new ArgumentOutOfRangeException(nameof(liveViews), liveViews, $"活跃视图数必须在 0 到 {MaxLiveViews} 之间。");

        long history = (long)Math.Min(tabCount, Math.Max(0, tabCount)) * HistoryBytesFor(level, activeTab: false);
        long windows = (long)liveViews * OutputWindowBytes;
        return history + windows;
    }
}
