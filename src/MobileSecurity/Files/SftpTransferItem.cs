using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>队列任务状态（任务书要求的五态：排队 / 传输中 / 完成 / 取消 / 失败）。</summary>
public enum SftpTransferState
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Canceled = 3,
    Failed = 4,
}

public enum SftpTransferDirection
{
    Upload = 0,
    Download = 1,
}

/// <summary>取消原因（UI 文案与"能不能续传"都依赖它）。</summary>
public enum SftpTransferCancelReason
{
    /// <summary>用户点了取消。</summary>
    User = 0,

    /// <summary>SFTP 通道断开 / 标签关闭。</summary>
    Disconnected = 1,

    /// <summary>iOS 切到后台（系统随时会挂起进程，必须主动中止并提示）。</summary>
    Background = 2,

    /// <summary>冲突策略选择了"跳过"。</summary>
    PolicySkipped = 3,
}

/// <summary>同名冲突策略（上传时生效；下载的覆盖确认由平台选择器负责）。</summary>
public enum SftpConflictPolicy
{
    /// <summary>由 UI 询问用户：队列在检测到同名时抛 <see cref="SftpConflictDetectedException"/>，不入队、不暂存。</summary>
    Ask = 0,

    /// <summary>覆盖：<c>TransferPlan.Replace=true</c>，Core 先拷权限再 POSIX rename（原子替换，<c>RemoteFiles.Transfers.cs:181-190</c>）。</summary>
    Overwrite = 1,

    /// <summary>跳过同名项。</summary>
    Skip = 2,

    /// <summary>改名（<c>name (1).ext</c>，直到远端不存在）。</summary>
    Rename = 3,
}

/// <summary>检测到同名远端文件，需要 UI 决策（携带目标路径，便于文案展示）。</summary>
public sealed class SftpConflictDetectedException(string remotePath)
    : IOException($"远端已存在同名文件：{remotePath}")
{
    public string RemotePath { get; } = remotePath;
}

/// <summary>
/// T10 的后台保活接缝。首版 Android 传 <c>null</c>（不做前台服务），
/// T10 再注入真实现；iOS 永远 <c>null</c>（无等价能力，切后台必须中止）。
/// </summary>
public interface ITransferKeepAlive
{
    bool Supported { get; }

    Task BeginAsync(string title, int itemCount, CancellationToken cancellationToken);

    Task EndAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 一条传输任务。**不暴露暂存路径给 UI**：<see cref="DisplayName"/> 是远端名/来源名；
/// 内部路径只以 <c>internal</c> 成员存在，避免 UI 层把 App 私有 Cache 路径写进日志或剪贴板。
/// </summary>
public sealed class SftpTransferItem
{
    private long bytes;
    private int lastPercent = -1;
    /// <summary>状态由泵线程写、UI 线程读：用 volatile 建立发布/获取语义（见 Mark* 的赋值顺序）。</summary>
    private volatile SftpTransferState state = SftpTransferState.Queued;

    internal SftpTransferItem(
        SftpTransferDirection direction,
        string displayName,
        string remotePath,
        string? stagedPath,
        long size,
        TransferPlan? plan,
        IFileDestination? destination)
    {
        Id = Guid.NewGuid();
        Direction = direction;
        DisplayName = displayName;
        RemotePath = remotePath;
        StagedPath = stagedPath;
        Size = Math.Max(0, size);
        Plan = plan;
        Destination = destination;
    }

    public Guid Id { get; }

    public SftpTransferDirection Direction { get; }

    /// <summary>用户可见名字（远端文件名 / 选择器给的来源名）。</summary>
    public string DisplayName { get; }

    /// <summary>远端绝对路径（上传目标 / 下载来源）。</summary>
    public string RemotePath { get; }

    public long Size { get; }

    public long Bytes => Interlocked.Read(ref bytes);

    public SftpTransferState State => state;

    public string? Failure { get; private set; }

    /// <summary>
    /// 下载完成但还没导出到用户目标（iOS 的 <c>UIDocumentPicker</c> 导出模式必须**先有文件**，
    /// 所以 iOS 走"先下载到暂存 → 再让用户选保存位置"。Android 的 SAF 目标在下载前就已选好，
    /// 因此恒为 <c>false</c>）。
    /// </summary>
    public bool AwaitingExport { get; private set; }

    /// <summary>是否已成功导出到用户目标。</summary>
    public bool Exported { get; private set; }

    public SftpTransferCancelReason? CancelReason { get; private set; }

    public double Progress => State == SftpTransferState.Completed
        ? 100
        : Size <= 0 ? 0 : Math.Min(100, 100d * Bytes / Size);

    /// <summary>MAUI 的 <c>ProgressBar.Progress</c> 要求 0..1。</summary>
    public double ProgressFraction => Progress / 100d;

    public string StateText => State switch
    {
        SftpTransferState.Queued => "排队中",
        SftpTransferState.Running => "传输中",
        SftpTransferState.Completed => "已完成",
        SftpTransferState.Failed => "失败",
        _ => CancelReason == SftpTransferCancelReason.PolicySkipped ? "已跳过" : "已取消",
    };

    /// <summary>进度/状态变化的唯一出口（进度已节流；MAUI 侧自行切主线程）。</summary>
    public event Action<SftpTransferItem>? Updated;

    /// <summary>Core 的计划（测试断言改名/覆盖策略时读取）。</summary>
    public TransferPlan? Plan { get; internal set; }

    /// <summary>收到并上报的进度次数（断言"不是每 4 KiB 刷一次 UI"）。</summary>
    public int ProgressReports { get; private set; }

    /// <summary>暂存路径（仅内部：上传源 / 下载中转）。</summary>
    internal string? StagedPath { get; }

    internal IFileDestination? Destination { get; }

    /// <summary>取消请求的原因（由队列写入，泵在收尾时读取）。</summary>
    internal SftpTransferCancelReason? PendingCancel { get; set; }

    internal void MarkRunning()
    {
        state = SftpTransferState.Running;
        Notify();
    }

    /// <summary>
    /// 进度节流：Core 已把 <c>Report</c> 压到 ~100 ms（<c>RemoteFiles.Transfers.cs:143-147</c>），
    /// 这里再按"整数百分比变化"兜一层——小文件永远不会把 UI 刷爆，
    /// 而 100% 一定上报（完成那一刻的可视确认）。
    /// </summary>
    internal void ReportProgress(long value)
    {
        Interlocked.Exchange(ref bytes, value);
        int percent = Size <= 0 ? 100 : (int)Math.Min(100, 100 * value / Size);
        if (percent != 100 && percent == Volatile.Read(ref lastPercent)) return;
        Volatile.Write(ref lastPercent, percent);
        ProgressReports++;
        Notify();
    }

    internal void MarkCompleted()
    {
        Interlocked.Exchange(ref bytes, Size);
        Failure = null;
        // 先写字段、最后写 volatile state：读侧只要看到 Completed，前面的字段一定可见。
        state = SftpTransferState.Completed;
        Notify();
    }

    internal void MarkCanceled(SftpTransferCancelReason reason)
    {
        CancelReason = reason;
        state = SftpTransferState.Canceled;
        Notify();
    }

    internal void MarkAwaitingExport()
    {
        AwaitingExport = true;
        Notify();
    }

    internal void MarkExported()
    {
        AwaitingExport = false;
        Exported = true;
        Notify();
    }

    internal void MarkExportAborted()
    {
        AwaitingExport = false;
        Notify();
    }

    internal void MarkFailed(string message)
    {
        Failure = message;
        state = SftpTransferState.Failed;
        Notify();
    }

    private void Notify() => Updated?.Invoke(this);
}
