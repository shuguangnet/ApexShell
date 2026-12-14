using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.MonitorChecks;

/// <summary>
/// 可编排的监控会话替身：按队列返回快照或抛异常，记录读取/终止次数与取消令牌。
/// 不依赖任何网络与 SSH.NET。
/// </summary>
internal sealed class FakeMonitorSession(bool supports = true) : IMonitorSession
{
    private readonly Queue<object> scripted = new();

    public bool SupportsMonitor { get; } = supports;

    public SystemSnapshot? LastSystemSample { get; set; }

    public int Reads { get; private set; }

    public int Terminations { get; private set; }

    public List<ProcessInfo> Terminated { get; } = [];

    public CancellationToken LastToken { get; private set; }

    /// <summary>设置后 <see cref="ReadSystemAsync"/> 会挂起，用于验证"暂停取消在途请求"。</summary>
    public TaskCompletionSource? Gate { get; set; }

    public void Enqueue(SystemSnapshot snapshot) => scripted.Enqueue(snapshot);

    public void Enqueue(Exception error) => scripted.Enqueue(error);

    public async Task<SystemSnapshot> ReadSystemAsync(CancellationToken token)
    {
        Reads++;
        LastToken = token;

        if (Gate is { } gate) await gate.Task.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        if (scripted.Count == 0)
        {
            if (LastSystemSample is { } cached) return cached;
            throw new InvalidOperationException("测试脚本里没有更多快照。");
        }

        object next = scripted.Dequeue();
        if (next is Exception error) throw error;

        LastSystemSample = (SystemSnapshot)next;
        return LastSystemSample;
    }

    public Task TerminateAsync(ProcessInfo process, CancellationToken token)
    {
        Terminations++;
        Terminated.Add(process);
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}

/// <summary>可手动推进的 UTC 时钟（引擎的所有间隔判定都走它，测试里没有真实等待）。</summary>
internal sealed class ManualClock(DateTime start)
{
    public DateTime UtcNow { get; private set; } = start;

    public void Advance(TimeSpan delta) => UtcNow += delta;
}

internal static class Snapshots
{
    internal static SystemSnapshot Build(
        DateTime sampled,
        long total,
        long idle,
        long received,
        long sent,
        long memory = 8L * 1024 * 1024 * 1024,
        long available = 4L * 1024 * 1024 * 1024,
        long disk = 100L * 1024 * 1024 * 1024,
        long used = 25L * 1024 * 1024 * 1024,
        long swapTotal = 0,
        long swapFree = 0,
        long uptime = 3600,
        string load = "0.10  0.20  0.30",
        IReadOnlyList<ProcessInfo>? processes = null,
        IReadOnlyList<MountInfo>? mounts = null,
        IReadOnlyList<NetworkCounters>? interfaces = null) =>
        new(sampled, total, idle, memory, available, disk, used, received, sent,
            processes ?? [], uptime, load, swapTotal, swapFree, mounts, interfaces);
}

internal static class Fixtures
{
    internal static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static ProcessInfo Process(int id, string name, double cpu = 0, double memory = 0, long resident = 0) =>
        new(id, cpu, memory, "Mon Dec 1 10:11:12 2025", name, resident);

    internal static MonitorPollingInput Active() => new(
        PanelVisible: true,
        IsActiveTab: true,
        IsForeground: true,
        ScreenOn: true,
        ExecChannelDisabled: false,
        MeteredNetwork: false,
        DataSaver: false,
        AutoRefreshEnabled: true);
}
