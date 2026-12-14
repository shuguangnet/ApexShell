using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>一次 CPU 采样（两次连续 <see cref="SystemSnapshot"/> 的差值）。</summary>
public readonly record struct MonitorCpuSample(double Percent);

/// <summary>一次网络吞吐采样：上下行字节每秒 + 真实采样间隔（秒）。</summary>
public readonly record struct MonitorRateSample(double DownBytesPerSecond, double UpBytesPerSecond, double Seconds);

/// <summary>单张网卡的明细（速率可能为 null = 首次出现或计数器重置）。</summary>
public sealed record MonitorInterfaceRate(
    string Name,
    long Received,
    long Sent,
    double? DownBytesPerSecond,
    double? UpBytesPerSecond);

/// <summary>单个挂载点的使用率。</summary>
public sealed record MonitorMountUsage(string Name, long Capacity, long Free, double? UsedPercent);

/// <summary>
/// 趋势图的一个点。<see cref="CpuPercent"/> / 速率可空：首次采样、计数器重置、
/// 时间戳倒流时保持"空点"，绘图器直接断线（不画 0，避免伪造数据）。
/// </summary>
public readonly record struct MonitorPoint(
    DateTime Sampled,
    double? CpuPercent,
    double? MemoryPercent,
    double? DownBytesPerSecond,
    double? UpBytesPerSecond);

/// <summary>
/// 一帧完整的监控数据（不可变）。由 <see cref="MonitorMetrics.Build"/> 从
/// <see cref="SystemSnapshot"/> 投影出来，字段与桌面 <c>MonitorPanel.ApplySnapshot</c>
/// （<c>MonitorPanel.xaml.cs:100-121</c>）一一对应。
/// </summary>
public sealed record MonitorFrame(
    DateTime Sampled,
    double? CpuPercent,
    double? MemoryPercent,
    long MemoryUsed,
    long MemoryTotal,
    double? SwapPercent,
    long SwapUsed,
    long SwapTotal,
    double? RootDiskPercent,
    long RootDiskUsed,
    long RootDiskTotal,
    double? DownBytesPerSecond,
    double? UpBytesPerSecond,
    long Uptime,
    string Load,
    int ProcessCount,
    IReadOnlyList<MonitorMountUsage> Mounts,
    IReadOnlyList<MonitorInterfaceRate> Interfaces,
    IReadOnlyList<ProcessInfo> Processes);

/// <summary>
/// 纯函数指标层：**不碰 IO、不碰计时器、不碰 UI**。
/// <para>
/// 与桌面 <c>MonitorPanel.ApplySnapshot</c>（<c>MonitorPanel.xaml.cs:100-121</c>）的差异只有三处，
/// 全部是"防止异常样本污染 UI"的加固（桌面缺失，移动端必须补）：
/// <list type="number">
/// <item>ΔIdle &lt; 0 或 ΔIdle &gt; ΔTotal ⇒ 视为计数器重置，返回 <c>null</c>（桌面会 clamp 成 100%）；</item>
/// <item>采样间隔 &lt; <see cref="MinRateSeconds"/> 或 &gt; <see cref="MaxRateSeconds"/> ⇒ 不计算速率
///       （桌面用 <c>Math.Max(.001, seconds)</c>，0.0005 秒会被放大 1000 倍）；</item>
/// <item>字节差 &lt; 0（计数器回绕 / 网卡重建）⇒ 不计算速率，而不是输出负值。</item>
/// </list>
/// </para>
/// </summary>
public static class MonitorMetrics
{
    /// <summary>
    /// 速率计算的最小间隔（秒）。低于它的两次样本视为"同一次"：
    /// 移动端一次 UI 抖动就可能触发连续两次读取（Core 会复用 in-flight 请求，两次拿到**同一个**
    /// <see cref="SystemSnapshot"/>，ΔS = 0），此时除以 0 会得到 ∞。
    /// </summary>
    public const double MinRateSeconds = 0.05;

    /// <summary>
    /// 速率计算的最大间隔（秒）。超过 1 小时的平均速率对用户没有意义，
    /// 而且 <c>long</c> 字节计数器在长时间挂起后可能已回绕（32 位内核计数器）。
    /// </summary>
    public const double MaxRateSeconds = 3600;

    /// <summary>
    /// 使用率百分比，分母 ≤ 0 时返回 <c>null</c>（桌面 <c>Percent</c> 返回 "—"，<c>MonitorPanel.xaml.cs:80</c>）。
    /// 结果保证是 finite 且落在 0..100。
    /// </summary>
    public static double? Percent(long used, long total)
    {
        if (total <= 0) return null;
        long bounded = Math.Clamp(used, 0, total);
        double percent = 100.0 * bounded / total;
        return double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : null;
    }

    /// <summary>
    /// CPU 利用率：与桌面完全相同的公式 <c>(ΔTotal − ΔIdle) / ΔTotal</c>
    /// （<c>MonitorPanel.xaml.cs:105-106</c>），但把"不可能的差值"判为无效样本。
    /// <para>第一次采样（<paramref name="previous"/> 为 null）一定返回 <c>null</c>：不虚报 100%。</para>
    /// </summary>
    public static MonitorCpuSample? Cpu(SystemSnapshot? previous, SystemSnapshot next)
    {
        if (previous is null) return null;

        // 严格增长才算有效窗口（Total 不变 = 同一次读取被复用，Core 的 sampleRequest 行为）。
        if (next.Total <= previous.Total) return null;

        long total = next.Total - previous.Total;
        long idle = next.Idle - previous.Idle;

        // ΔIdle < 0：/proc/stat 计数器回绕或虚拟机热迁移重置。
        if (idle < 0) return null;

        // ΔIdle > ΔTotal：样本自相矛盾（例如 32 位溢出后 Total 先回绕）。
        if (idle > total) return null;

        double percent = 100.0 * (total - idle) / total;
        if (!double.IsFinite(percent)) return null;
        return new MonitorCpuSample(Math.Clamp(percent, 0, 100));
    }

    /// <summary>
    /// 网络吞吐：<c>Δ字节 / Δ秒</c>，上下行分开（桌面 <c>MonitorPanel.xaml.cs:109-111</c>）。
    /// 间隔取真实时间差，最小 50 ms、最大 1 小时，且拒绝负值与 NaN。
    /// </summary>
    public static MonitorRateSample? Network(SystemSnapshot? previous, SystemSnapshot next)
    {
        if (previous is null) return null;

        double seconds = (next.Sampled - previous.Sampled).TotalSeconds;
        if (!IsUsableInterval(seconds)) return null;

        long down = next.Received - previous.Received;
        long up = next.Sent - previous.Sent;
        if (down < 0 || up < 0) return null;   // 计数器重置

        double downRate = down / seconds;
        double upRate = up / seconds;
        if (!double.IsFinite(downRate) || !double.IsFinite(upRate)) return null;
        return new MonitorRateSample(downRate, upRate, seconds);
    }

    /// <summary>间隔是否可用于速率除法。负值 = 时间戳倒流（设备 NTP 校正、切后台后时钟回拨）。</summary>
    public static bool IsUsableInterval(double seconds) =>
        double.IsFinite(seconds) && seconds >= MinRateSeconds && seconds <= MaxRateSeconds;

    /// <summary>
    /// 多网卡明细。<see cref="SystemSnapshot.Interfaces"/> 来自
    /// <c>LinuxMonitor.Probe</c> 的 <c>nic</c> 行（<c>LinuxMonitor.cs:23</c>，已排除 <c>lo</c>）。
    /// 按网卡名 **Ordinal** 匹配上一帧；新出现的网卡、计数器重置的网卡都返回 null 速率。
    /// </summary>
    public static IReadOnlyList<MonitorInterfaceRate> Interfaces(SystemSnapshot? previous, SystemSnapshot next)
    {
        IReadOnlyList<NetworkCounters> current = next.Interfaces ?? [];
        if (current.Count == 0) return [];

        Dictionary<string, NetworkCounters>? prior = null;
        if (previous?.Interfaces is { Count: > 0 } previousList)
        {
            prior = new Dictionary<string, NetworkCounters>(previousList.Count, StringComparer.Ordinal);
            foreach (NetworkCounters item in previousList) prior[item.Name] = item;
        }

        double seconds = 0;
        bool rateAllowed = false;
        if (previous is not null)
        {
            seconds = (next.Sampled - previous.Sampled).TotalSeconds;
            rateAllowed = IsUsableInterval(seconds);
        }

        List<MonitorInterfaceRate> result = new(current.Count);
        foreach (NetworkCounters item in current)
        {
            double? down = null, up = null;
            if (rateAllowed && prior is not null && prior.TryGetValue(item.Name, out NetworkCounters? old))
            {
                long deltaDown = item.Received - old.Received;
                long deltaUp = item.Sent - old.Sent;
                if (deltaDown >= 0 && deltaUp >= 0)
                {
                    double downRate = deltaDown / seconds;
                    double upRate = deltaUp / seconds;
                    if (double.IsFinite(downRate) && double.IsFinite(upRate))
                    {
                        down = downRate;
                        up = upRate;
                    }
                }
            }
            result.Add(new MonitorInterfaceRate(item.Name, item.Received, item.Sent, down, up));
        }

        // 稳定顺序：按网卡名排序，UI 不会因 /proc/net/dev 顺序变化而跳动。
        result.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return result;
    }

    /// <summary>
    /// 从两次快照投影出一帧。<paramref name="previous"/> 为 null 时 CPU 与速率都是 null
    /// （首次采样只显示内存/磁盘/负载/进程，绝不虚报 100% CPU）。
    /// </summary>
    public static MonitorFrame Build(SystemSnapshot? previous, SystemSnapshot next)
    {
        ArgumentNullException.ThrowIfNull(next);

        MonitorCpuSample? cpu = Cpu(previous, next);
        MonitorRateSample? rate = Network(previous, next);

        long memoryUsed = Math.Max(0, next.MemoryBytes - next.AvailableBytes);
        double? memoryPercent = Percent(memoryUsed, next.MemoryBytes);

        long swapTotal = Math.Max(0, next.SwapTotal);
        long swapFree = Math.Clamp(next.SwapFree, 0, swapTotal);
        long swapUsed = swapTotal > 0 ? swapTotal - swapFree : 0;
        double? swapPercent = swapTotal > 0 ? Percent(swapUsed, swapTotal) : null;

        IReadOnlyList<MountInfo> mountSource = next.Mounts ?? [];
        List<MonitorMountUsage> mounts = new(mountSource.Count);
        foreach (MountInfo mount in mountSource)
        {
            long used = Math.Max(0, mount.Capacity - mount.Free);
            mounts.Add(new MonitorMountUsage(mount.Name, mount.Capacity, mount.Free, Percent(used, mount.Capacity)));
        }

        return new MonitorFrame(
            Sampled: next.Sampled,
            CpuPercent: cpu?.Percent,
            MemoryPercent: memoryPercent,
            MemoryUsed: memoryUsed,
            MemoryTotal: Math.Max(0, next.MemoryBytes),
            SwapPercent: swapPercent,
            SwapUsed: swapUsed,
            SwapTotal: swapTotal,
            RootDiskPercent: Percent(next.DiskUsed, next.DiskBytes),
            RootDiskUsed: Math.Max(0, next.DiskUsed),
            RootDiskTotal: Math.Max(0, next.DiskBytes),
            DownBytesPerSecond: rate?.DownBytesPerSecond,
            UpBytesPerSecond: rate?.UpBytesPerSecond,
            Uptime: next.Uptime,
            Load: string.IsNullOrWhiteSpace(next.Load) ? "—" : next.Load,
            ProcessCount: next.Processes?.Count ?? 0,
            Mounts: mounts,
            Interfaces: Interfaces(previous, next),
            Processes: next.Processes ?? []);
    }

    /// <summary>把一帧压成趋势点（CPU / 内存 / 上下行）。</summary>
    public static MonitorPoint Point(MonitorFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new MonitorPoint(
            frame.Sampled,
            frame.CpuPercent,
            frame.MemoryPercent,
            frame.DownBytesPerSecond,
            frame.UpBytesPerSecond);
    }
}
