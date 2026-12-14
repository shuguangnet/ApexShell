using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.MonitorChecks;

internal static class MetricsChecks
{
    internal static void Run()
    {
        FirstSampleNeverReportsCpuOrRate();
        CpuMatchesDesktopFormula();
        CpuRejectsWrappedCounters();
        NetworkUsesRealInterval();
        NetworkRejectsBadIntervals();
        NetworkRejectsCounterReset();
        PercentNeverProducesNaN();
        MemorySwapDiskPercent();
        MountsAndInterfaces();
        FrameCarriesProcesses();
        Harness.Pass("MonitorMetrics");
    }

    private static void FirstSampleNeverReportsCpuOrRate()
    {
        SystemSnapshot next = Snapshots.Build(Fixtures.Start, 1000, 700, 5000, 800);
        MonitorFrame frame = MonitorMetrics.Build(null, next);

        Harness.Check(frame.CpuPercent is null, "首次采样 CPU 必须是 null（不能虚报 100%）");
        Harness.Check(frame.DownBytesPerSecond is null, "首次采样下行必须是 null");
        Harness.Check(frame.UpBytesPerSecond is null, "首次采样上行必须是 null");
        Harness.Equal(0, frame.Interfaces.Count, "没有 Interfaces 时不产生条目");
        Harness.Check(MonitorMetrics.Cpu(null, next) is null, "Cpu(null, next) 为 null");
        Harness.Check(MonitorMetrics.Network(null, next) is null, "Network(null, next) 为 null");
    }

    private static void CpuMatchesDesktopFormula()
    {
        // 桌面 MonitorPanel.xaml.cs:105-106：Percent(total - (next.Idle - prev.Idle), total)
        SystemSnapshot previous = Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0);
        SystemSnapshot next = Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 0, 0);

        MonitorCpuSample? cpu = MonitorMetrics.Cpu(previous, next);
        Harness.Check(cpu is not null, "ΔTotal=400 / ΔIdle=200 可计算");
        Harness.Equal(50.0, Math.Round(cpu!.Value.Percent, 6), "CPU = 50%");

        // 0%：ΔIdle == ΔTotal
        Harness.Equal(0.0, Math.Round(MonitorMetrics.Cpu(
            Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0),
            Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 1100, 0, 0))!.Value.Percent, 6), "0% CPU");

        // 100%：ΔIdle == 0
        Harness.Equal(100.0, Math.Round(MonitorMetrics.Cpu(
            Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0),
            Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 700, 0, 0))!.Value.Percent, 6), "100% CPU");

        // 结果永远落在 0..100
        MonitorCpuSample sample = MonitorMetrics.Cpu(
            Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0),
            Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 0, 0))!.Value;
        Harness.Check(sample.Percent >= 0 && sample.Percent <= 100, "CPU 落在 0..100");
    }

    private static void CpuRejectsWrappedCounters()
    {
        SystemSnapshot previous = Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0);

        // Total 不增长：Core 复用同一次读取（SshTransport.cs:354），必然出现，不能算成 0% 或 NaN。
        Harness.Check(MonitorMetrics.Cpu(previous, Snapshots.Build(Fixtures.Start, 1000, 800, 0, 0)) is null,
            "ΔTotal=0 视为无效窗口");

        // ΔIdle < 0：/proc/stat 回绕。
        Harness.Check(MonitorMetrics.Cpu(previous, Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 100, 0, 0)) is null,
            "ΔIdle < 0 视为计数器重置");

        // ΔIdle > ΔTotal：样本自相矛盾。
        Harness.Check(MonitorMetrics.Cpu(
            Snapshots.Build(Fixtures.Start, 1000, 100, 0, 0),
            Snapshots.Build(Fixtures.Start.AddSeconds(3), 1100, 1000, 0, 0)) is null,
            "ΔIdle > ΔTotal 视为异常样本");

        // Total 倒退。
        Harness.Check(MonitorMetrics.Cpu(
            Snapshots.Build(Fixtures.Start, 2000, 700, 0, 0),
            Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 0, 0)) is null,
            "Total 倒退视为异常样本");
    }

    private static void NetworkUsesRealInterval()
    {
        SystemSnapshot previous = Snapshots.Build(Fixtures.Start, 1000, 700, 1000, 500);
        SystemSnapshot next = Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 7000, 800);

        MonitorRateSample? rate = MonitorMetrics.Network(previous, next);
        Harness.Check(rate is not null, "3 秒间隔可计算");
        Harness.Equal(3.0, Math.Round(rate!.Value.Seconds, 6), "真实间隔 = 3 秒");
        Harness.Equal(2000.0, Math.Round(rate.Value.DownBytesPerSecond, 6), "下行 = 6000 B / 3 s");
        Harness.Equal(100.0, Math.Round(rate.Value.UpBytesPerSecond, 6), "上行 = 300 B / 3 s");
    }

    private static void NetworkRejectsBadIntervals()
    {
        SystemSnapshot previous = Snapshots.Build(Fixtures.Start, 1000, 700, 1000, 500);

        Harness.Check(MonitorMetrics.Network(previous, Snapshots.Build(Fixtures.Start, 1400, 900, 7000, 800)) is null,
            "同一时间戳（ΔS=0）不计算，避免除零得到 ∞");

        Harness.Check(MonitorMetrics.Network(previous, Snapshots.Build(Fixtures.Start.AddSeconds(-1), 1400, 900, 7000, 800)) is null,
            "时间戳倒流不计算");

        Harness.Check(MonitorMetrics.Network(previous, Snapshots.Build(Fixtures.Start.AddMilliseconds(20), 1400, 900, 7000, 800)) is null,
            "20 ms < MinRateSeconds 不计算（桌面 Math.Max(.001) 会放大 1000 倍）");

        Harness.Check(MonitorMetrics.Network(previous, Snapshots.Build(Fixtures.Start.AddHours(2), 1400, 900, 7000, 800)) is null,
            "2 小时 > MaxRateSeconds 不计算");

        Harness.Check(MonitorMetrics.IsUsableInterval(3), "3 秒可用");
        Harness.Check(!MonitorMetrics.IsUsableInterval(double.NaN), "NaN 不可用");
        Harness.Check(!MonitorMetrics.IsUsableInterval(double.PositiveInfinity), "∞ 不可用");
    }

    private static void NetworkRejectsCounterReset()
    {
        SystemSnapshot previous = Snapshots.Build(Fixtures.Start, 1000, 700, 9000, 500);

        Harness.Check(MonitorMetrics.Network(previous, Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 100, 800)) is null,
            "接收计数器回绕 → 不输出负速率");

        Harness.Check(MonitorMetrics.Network(previous, Snapshots.Build(Fixtures.Start.AddSeconds(3), 1400, 900, 9500, 10)) is null,
            "发送计数器回绕 → 不输出负速率");
    }

    private static void PercentNeverProducesNaN()
    {
        Harness.Check(MonitorMetrics.Percent(5, 0) is null, "分母 0 → null（不是 NaN/∞）");
        Harness.Check(MonitorMetrics.Percent(5, -1) is null, "负分母 → null");
        Harness.Equal(0.0, MonitorMetrics.Percent(-5, 100)!.Value, "负分子夹到 0");
        Harness.Equal(100.0, MonitorMetrics.Percent(200, 100)!.Value, "超量分子夹到 100");
        Harness.Equal(50.0, Math.Round(MonitorMetrics.Percent(50, 100)!.Value, 6), "正常 50%");
        Harness.Check(!double.IsNaN(MonitorMetrics.Percent(0, 0) ?? 0), "null 路径不会返回 NaN");
    }

    private static void MemorySwapDiskPercent()
    {
        SystemSnapshot next = Snapshots.Build(
            Fixtures.Start, 1000, 700, 0, 0,
            memory: 8L << 30, available: 2L << 30,
            disk: 100L << 30, used: 40L << 30,
            swapTotal: 4L << 30, swapFree: 1L << 30);

        MonitorFrame frame = MonitorMetrics.Build(null, next);
        Harness.Equal(75.0, Math.Round(frame.MemoryPercent!.Value, 6), "内存 (8-2)/8 = 75%");
        Harness.Equal(6L << 30, frame.MemoryUsed, "已用内存 = 6 GiB");
        Harness.Equal(75.0, Math.Round(frame.SwapPercent!.Value, 6), "Swap (4-1)/4 = 75%");
        Harness.Equal(3L << 30, frame.SwapUsed, "已用 Swap = 3 GiB");
        Harness.Equal(40.0, Math.Round(frame.RootDiskPercent!.Value, 6), "根盘 40%");

        MonitorFrame noSwap = MonitorMetrics.Build(null, Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0, swapTotal: 0, swapFree: -1));
        Harness.Check(noSwap.SwapPercent is null, "无 Swap → 百分比 null（不是 0/NaN）");
        Harness.Equal(0L, noSwap.SwapUsed, "无 Swap → 已用 0");
    }

    private static void MountsAndInterfaces()
    {
        SystemSnapshot withMounts = Snapshots.Build(
            Fixtures.Start, 1000, 700, 0, 0,
            mounts: [new MountInfo("/", 100L << 30, 60L << 30), new MountInfo("/data", 0, 0)]);

        MonitorFrame frame = MonitorMetrics.Build(null, withMounts);
        Harness.Equal(2, frame.Mounts.Count, "两个挂载点");
        Harness.Equal(40.0, Math.Round(frame.Mounts[0].UsedPercent!.Value, 6), "根挂载 40%");
        Harness.Check(frame.Mounts[1].UsedPercent is null, "容量 0 → null（不产生 NaN）");
        Harness.Equal("/data", frame.Mounts[1].Name, "挂载点名称保留");

        SystemSnapshot previous = Snapshots.Build(
            Fixtures.Start, 1000, 700, 1000, 500,
            interfaces: [new NetworkCounters("eth0", 1000, 500), new NetworkCounters("wlan0", 10, 10)]);

        SystemSnapshot next = Snapshots.Build(
            Fixtures.Start.AddSeconds(2), 1200, 800, 5000, 1500,
            interfaces: [new NetworkCounters("eth0", 5000, 1500), new NetworkCounters("wlan0", 5, 10), new NetworkCounters("eth1", 100, 100)]);

        IReadOnlyList<MonitorInterfaceRate> rates = MonitorMetrics.Interfaces(previous, next);
        Harness.Equal(3, rates.Count, "三张网卡");
        Harness.Equal("eth0", rates[0].Name, "按名称 Ordinal 排序：eth0");
        Harness.Equal("eth1", rates[1].Name, "按名称 Ordinal 排序：eth1");
        Harness.Equal("wlan0", rates[2].Name, "按名称 Ordinal 排序：wlan0");
        Harness.Equal(2000.0, Math.Round(rates[0].DownBytesPerSecond!.Value, 6), "eth0 下行 4000 B / 2 s");
        Harness.Check(rates[1].DownBytesPerSecond is null, "eth1 首次出现 → 速率 null");
        Harness.Check(rates[2].DownBytesPerSecond is null, "wlan0 计数器重置 → 速率 null");
        Harness.Equal(5000L, rates[0].Received, "累计接收原样保留");
    }

    private static void FrameCarriesProcesses()
    {
        ProcessInfo[] processes =
        [
            Fixtures.Process(230, "sample service", 12.5, 2.0, 20480),
            Fixtures.Process(450, "nginx", 3.0, 1.0, 8192)
        ];

        MonitorFrame frame = MonitorMetrics.Build(null, Snapshots.Build(Fixtures.Start, 1000, 700, 0, 0, processes: processes));
        Harness.Equal(2, frame.ProcessCount, "进程数");
        Harness.Equal(2, frame.Processes.Count, "进程列表原样传递");
        Harness.Equal(230, frame.Processes[0].Id, "PID 保留");
        Harness.Equal("sample service", frame.Processes[0].Name, "名称保留（含空格）");
        Harness.Equal("0.10  0.20  0.30", frame.Load, "负载文本保留双空格口径");
    }
}
