using SshWorkbench.Core;

namespace ApexShell.Mobile.MonitorChecks;

/// <summary>
/// <see cref="LinuxMonitor.Parse"/> 的边界联合测试。
/// <para>
/// 这是 T9 唯一直接测 Core 的地方：<c>LinuxMonitor</c> 是 public static（<c>LinuxMonitor.cs:12</c>），
/// <c>Parse</c> 是 public（<c>:29</c>），所以"桌面与移动端共用同一个解析器"这件事可以被断言，
/// 不需要复制一份解析逻辑。
/// </para>
/// </summary>
internal static class ParseChecks
{
    internal static void Run()
    {
        ParsesMinimalOutput();
        ParsesFullOutput();
        RejectsShortOutput();
        RejectsBadHeader();
        RejectsBadNumber();
        IgnoresUnknownLines();
        HandlesCrlf();
        DropsMountPathWithSpaces();
        Harness.Pass("LinuxMonitor.Parse");
    }

    private const string Minimal = """
        cpu 1400 900
        mem 8589934592 4294967296
        disk 107374182400 26843545600
        net 7000 800
        """;

    private const string Full = """
        cpu 1400 900
        mem 8589934592 4294967296
        disk 107374182400 26843545600
        net 7000 800
        nic eth0 7000 800
        up 86400
        load 0.15 0.20 0.30
        swap 4294967296 1073741824
        mount 107374182400 80530636800 /
        mount 214748364800 107374182400 /data
          230  1.5  0.2  10240 Mon Dec  1 10:11:12 2025 sample service
        """;

    private static void ParsesMinimalOutput()
    {
        SystemSnapshot snapshot = LinuxMonitor.Parse(Minimal);

        Harness.Equal(1400L, snapshot.Total, "Total");
        Harness.Equal(900L, snapshot.Idle, "Idle");
        Harness.Equal(8589934592L, snapshot.MemoryBytes, "MemTotal");
        Harness.Equal(4294967296L, snapshot.AvailableBytes, "MemAvailable");
        Harness.Equal(107374182400L, snapshot.DiskBytes, "根盘容量");
        Harness.Equal(26843545600L, snapshot.DiskUsed, "根盘已用");
        Harness.Equal(7000L, snapshot.Received, "累计接收");
        Harness.Equal(800L, snapshot.Sent, "累计发送");
        Harness.Equal(-1L, snapshot.Uptime, "缺失 up 行 → -1");
        Harness.Equal("—", snapshot.Load, "缺失 load 行 → —");
        Harness.Equal(-1L, snapshot.SwapTotal, "缺失 swap 行 → -1");
        Harness.Equal(-1L, snapshot.SwapFree, "缺失 swap 行 → -1");
        Harness.Equal(0, snapshot.Processes.Count, "没有 ps 行 → 0 个进程");
        Harness.Check(snapshot.Mounts is null || snapshot.Mounts.Count == 0, "没有 mount 行 → 空");
        Harness.Check(snapshot.Interfaces is null || snapshot.Interfaces.Count == 0, "没有 nic 行 → 空");
        Harness.Check(snapshot.Sampled.Kind == DateTimeKind.Utc, "Sampled 是 UTC");
    }

    private static void ParsesFullOutput()
    {
        SystemSnapshot snapshot = LinuxMonitor.Parse(Full);

        Harness.Equal(86400L, snapshot.Uptime, "uptime 秒");
        Harness.Equal("0.15  0.20  0.30", snapshot.Load, "负载用双空格拼接（与桌面显示一致）");
        Harness.Equal(4294967296L, snapshot.SwapTotal, "SwapTotal");
        Harness.Equal(1073741824L, snapshot.SwapFree, "SwapFree");

        Harness.Check(snapshot.Interfaces is { Count: 1 }, "一张网卡（lo 已由 Probe 排除）");
        Harness.Equal("eth0", snapshot.Interfaces![0].Name, "网卡名");
        Harness.Equal(7000L, snapshot.Interfaces[0].Received, "网卡累计接收");
        Harness.Equal(800L, snapshot.Interfaces[0].Sent, "网卡累计发送");

        Harness.Check(snapshot.Mounts is { Count: 2 }, "两个挂载点");
        Harness.Equal("/", snapshot.Mounts![0].Name, "根挂载路径");
        Harness.Equal(107374182400L, snapshot.Mounts[0].Capacity, "根挂载容量");
        Harness.Equal(80530636800L, snapshot.Mounts[0].Free, "根挂载可用");
        Harness.Equal("/data", snapshot.Mounts[1].Name, "第二挂载路径");

        Harness.Equal(1, snapshot.Processes.Count, "1 个进程");
        ProcessInfo process = snapshot.Processes[0];
        Harness.Equal(230, process.Id, "PID");
        Harness.Equal(1.5, process.Cpu, "CPU %");
        Harness.Equal(0.2, process.Memory, "MEM %");
        Harness.Equal(10240L * 1024, process.ResidentBytes, "RSS 从 KiB 转字节");
        Harness.Equal("Mon Dec 1 10:11:12 2025", process.StartTime, "lstart 归一化成单空格（供 TerminateCommand 精确比对）");
        Harness.Equal("sample service", process.Name, "comm 含空格时完整保留");
    }

    private static void RejectsShortOutput()
    {
        Harness.Throws<InvalidDataException>(() => LinuxMonitor.Parse(""), "空输出拒绝");
        Harness.Throws<InvalidDataException>(() => LinuxMonitor.Parse("cpu 1 2\nmem 3 4\ndisk 5 6"), "只有 3 行拒绝");
        Harness.Throws<InvalidDataException>(() => LinuxMonitor.Parse("Linux /proc is unavailable"), "非 Linux 提示拒绝");
    }

    private static void RejectsBadHeader()
    {
        Harness.Throws<InvalidDataException>(
            () => LinuxMonitor.Parse("cpuu 1400 900\nmem 1 2\ndisk 3 4\nnet 5 6"),
            "首行名字必须是 cpu");

        Harness.Throws<InvalidDataException>(
            () => LinuxMonitor.Parse("cpu 1400\nmem 1 2\ndisk 3 4\nnet 5 6"),
            "字段数不足拒绝");

        Harness.Throws<InvalidDataException>(
            () => LinuxMonitor.Parse("cpu 1400 900\nmem 1 2\ndisk 3 4\nnetx 5 6"),
            "第 4 行名字必须是 net");
    }

    private static void RejectsBadNumber()
    {
        Harness.Throws<InvalidDataException>(
            () => LinuxMonitor.Parse("cpu 1400 x\nmem 1 2\ndisk 3 4\nnet 5 6"),
            "非数字拒绝");

        Harness.Throws<InvalidDataException>(
            () => LinuxMonitor.Parse("cpu 1 2\nmem 3 4\ndisk 5 6\nnet 7"),
            "net 少一个字段拒绝");
    }

    private static void IgnoresUnknownLines()
    {
        SystemSnapshot snapshot = LinuxMonitor.Parse(Minimal + "\nweird 1 2\nzzz\nnic broken\nmount 1");
        Harness.Equal(1400L, snapshot.Total, "未知行不影响前 4 行");
        Harness.Equal(0, snapshot.Processes.Count, "未知行不产生进程");
        Harness.Check(snapshot.Interfaces is null || snapshot.Interfaces.Count == 0, "坏的 nic 行被忽略");
        Harness.Check(snapshot.Mounts is null || snapshot.Mounts.Count == 0, "坏的 mount 行被忽略");
    }

    private static void HandlesCrlf()
    {
        string crlf = Minimal.Replace("\n", "\r\n", StringComparison.Ordinal);
        SystemSnapshot snapshot = LinuxMonitor.Parse(crlf);
        Harness.Equal(1400L, snapshot.Total, "CRLF 输出正常解析");
        Harness.Equal(7000L, snapshot.Received, "CRLF 下 net 行正常");
    }

    private static void DropsMountPathWithSpaces()
    {
        // Core 的 mount 分支要求恰好 4 段（LinuxMonitor.cs:50-51 的 pattern），
        // 路径含空格时会被拆成 5 段而**静默丢弃**。这是 Core 的既有行为，
        // T9 不复制解析器、也不在移动端做"半个解析器"的修补（会与桌面结果不一致）。
        string output = Minimal + "\nmount 1073741824 536870912 /data/my disk";
        SystemSnapshot snapshot = LinuxMonitor.Parse(output);
        Harness.Check(snapshot.Mounts is null || snapshot.Mounts.Count == 0,
            "含空格的挂载路径被忽略（记录 Core 的已知限制，不是 T9 的回归）");
    }
}
