using System.Globalization;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum MonitorProcessSortKey
{
    Cpu,
    Memory,
    Resident,
    Id,
    Name
}

/// <summary>
/// 进程列表的本地查询（**不发网络请求**）：Core 一次 <c>ps</c> 已经取回最多 1000 行
/// （<c>LinuxMonitor.cs:26</c> 的 <c>head -n 1000</c>），搜索/排序/翻页全部在内存完成。
/// </summary>
public readonly record struct MonitorProcessQuery(
    string? Filter = null,
    MonitorProcessSortKey Sort = MonitorProcessSortKey.Cpu,
    bool Descending = true,
    int PageSize = MonitorProcessQuery.DefaultPageSize,
    int PageIndex = 0)
{
    /// <summary>远端上限口径：Core 的 <c>ps … | head -n 1000</c>（<c>LinuxMonitor.cs:26</c>）。</summary>
    public const int DefaultPageSize = 1000;

    /// <summary>单页硬上限（防止调用方传入超大值把 1000 行一次性塞进列表）。</summary>
    public const int MaxPageSize = 1000;

    /// <summary>
    /// **移动端一页显示多少行**（默认 50 ≈ 手机 5 屏）。
    /// <para>
    /// 与 <see cref="DefaultPageSize"/>（1000）刻意分开：1000 是"远端一次最多给多少行"的口径，
    /// 50 是"手机一页显示多少行"的口径。桌面用 WPF DataGrid 的虚拟化可以一次绑定 1000 行，
    /// 而 MAUI 的 <c>CollectionView</c> 每 3 秒收到 1000 次 <c>CollectionChanged</c>
    /// 会明显掉帧发热；50 行则把每次刷新的通知量降到 1/20，同时让"上一页/下一页"在
    /// 进程数 ≤ 1000 时仍然有意义（1000 行 = 20 页）。
    /// </para>
    /// </summary>
    public const int MobilePageSize = 50;

    /// <summary>与 Core 的 <c>head -n 1000</c> 对齐，避免"UI 只有 200 行但远端已经发了 1000 行"的误导。</summary>
    public static MonitorProcessQuery Default => new();
}

/// <summary>一页进程行 + 计数。</summary>
public sealed record MonitorProcessPage(
    IReadOnlyList<ProcessInfo> Rows,
    int Total,
    int Matching,
    int PageIndex,
    int PageCount)
{
    public bool HasPrevious => PageIndex > 0;
    public bool HasNext => PageIndex + 1 < PageCount;
}

/// <summary>
/// 进程搜索 / 排序 / 分页的纯函数实现。
/// <para>
/// 搜索口径与桌面**逐字一致**（<c>MonitorPanel.xaml.cs:138-139</c>）：
/// 名称 <c>Contains(OrdinalIgnoreCase)</c> **或** PID 文本 <c>Contains(Ordinal)</c>。
/// 排序在桌面是 <c>DataGrid.SortDescriptions</c>（WPF 反射排序），移动端改成显式比较器，
/// 并统一用 <c>ThenBy(Id)</c> 保证同分值的顺序稳定（否则每 3 秒刷新一次列表就会跳动）。
/// </para>
/// </summary>
public static class MonitorProcessFilter
{
    public static MonitorProcessPage Apply(IReadOnlyList<ProcessInfo> source, in MonitorProcessQuery query)
    {
        ArgumentNullException.ThrowIfNull(source);

        int pageSize = query.PageSize <= 0
            ? MonitorProcessQuery.DefaultPageSize
            : Math.Min(query.PageSize, MonitorProcessQuery.MaxPageSize);

        string filter = (query.Filter ?? string.Empty).Trim();
        List<ProcessInfo> matching = new(source.Count);
        foreach (ProcessInfo process in source)
        {
            if (filter.Length == 0 ||
                process.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                process.Id.ToString(CultureInfo.InvariantCulture).Contains(filter, StringComparison.Ordinal))
                matching.Add(process);
        }

        IOrderedEnumerable<ProcessInfo>? ordered = query.Sort switch
        {
            MonitorProcessSortKey.Memory => query.Descending
                ? matching.OrderByDescending(static p => p.Memory)
                : matching.OrderBy(static p => p.Memory),
            MonitorProcessSortKey.Resident => query.Descending
                ? matching.OrderByDescending(static p => p.ResidentBytes)
                : matching.OrderBy(static p => p.ResidentBytes),
            MonitorProcessSortKey.Id => query.Descending
                ? matching.OrderByDescending(static p => p.Id)
                : matching.OrderBy(static p => p.Id),
            MonitorProcessSortKey.Name => query.Descending
                ? matching.OrderByDescending(static p => p.Name, StringComparer.OrdinalIgnoreCase)
                : matching.OrderBy(static p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.Descending
                ? matching.OrderByDescending(static p => p.Cpu)
                : matching.OrderBy(static p => p.Cpu)
        };

        ProcessInfo[] sorted = ordered.ThenBy(static p => p.Id).ToArray();

        int pageCount = sorted.Length == 0 ? 1 : (sorted.Length + pageSize - 1) / pageSize;
        int pageIndex = Math.Clamp(query.PageIndex, 0, pageCount - 1);
        ProcessInfo[] rows = sorted.Skip(pageIndex * pageSize).Take(pageSize).ToArray();

        return new MonitorProcessPage(rows, source.Count, sorted.Length, pageIndex, pageCount);
    }
}

/// <summary>拒绝结束进程的原因。</summary>
public enum MonitorTerminationRefusal
{
    None,
    MissingProcess,
    InitProcess,
    InvalidStartTime
}

/// <summary>已经通过全部前置门控的终止请求（用于二次确认文案与日志）。</summary>
public sealed record MonitorTerminationRequest(string HostName, string Name, int Id, string StartTime);

/// <summary>拒绝结束时抛出的异常。UI 直接用 <see cref="Exception.Message"/> 显示。</summary>
public sealed class MonitorTerminationRefusedException(MonitorTerminationRefusal refusal, string message)
    : InvalidOperationException(message)
{
    public MonitorTerminationRefusal Refusal { get; } = refusal;
}

/// <summary>
/// 结束进程的**安全门控**。两道：
/// <list type="number">
/// <item>本地：PID ≤ 1 拒绝（桌面按钮的 <c>Id: &gt; 1</c> 只是禁用，移动端必须再校验一次，
///       因为命令可能来自其它 UI 路径/深链）；</item>
/// <item>远端：Core 的 <c>TerminateCommand</c> 用 <c>ps -p PID -o lstart=</c> 比对启动时间
///       （<c>LinuxMonitor.cs:74-81</c>），PID 被复用时抛 <see cref="ArgumentException"/>，
///       不会误杀。T9 不重复实现这一层（<c>TerminateCommand</c> 是 internal）。</item>
/// </list>
/// </summary>
public static class MonitorProcessTermination
{
    public static MonitorTerminationRequest Validate(string? hostName, ProcessInfo? process)
    {
        if (process is null)
            throw new MonitorTerminationRefusedException(
                MonitorTerminationRefusal.MissingProcess, "请先在列表里选择一个进程。");

        if (process.Id <= 1)
            throw new MonitorTerminationRefusedException(
                MonitorTerminationRefusal.InitProcess, "禁止结束 PID 1 或更低编号的进程（可能是 init/systemd）。");

        if (string.IsNullOrWhiteSpace(process.StartTime))
            throw new MonitorTerminationRefusedException(
                MonitorTerminationRefusal.InvalidStartTime, "缺少进程启动时间，无法防止 PID 复用。请刷新列表后重试。");

        string host = string.IsNullOrWhiteSpace(hostName) ? "服务器" : hostName.Trim();
        return new MonitorTerminationRequest(host, process.Name, process.Id, process.StartTime);
    }

    /// <summary>二次确认文案（与桌面 <c>MonitorPanel.xaml.cs:154-155</c> 同一措辞，补上主机名）。</summary>
    public static string ConfirmText(MonitorTerminationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return $"向 {request.HostName} 上的 {request.Name}（PID {request.Id}）发送终止信号？\n这可能会中断正在运行的服务。";
    }
}

/// <summary>
/// 刷新进程页时**精准保持选中行**的纯函数（可在 net10.0 单测里断言，不依赖 MAUI）。
/// <para>
/// 为什么必须有它：每 3 秒一帧都会重建 <c>ObservableCollection&lt;ProcessInfo&gt;</c>，
/// <c>Clear()</c> 会让 <c>CollectionView</c> 触发一次"空选中"的 <c>SelectionChanged</c>；
/// 若 View 直接把这个空选中写回 VM，用户刚选中准备结束的进程会被瞬间清空、
/// "结束进程…" 按钮变灰（评审阻断项 1(b)）。
/// </para>
/// <para>
/// 两道防线：① View 在 <c>MonitorViewModel.IsUpdatingProcesses</c> 期间忽略选中事件（瞬态通知）；
/// ② 刷新后用本函数按 <c>(Id, StartTime)</c> 在新页里找同一行——<c>StartTime</c> 是
/// <c>ps -o lstart=</c> 的启动时间，PID 被复用时不会误匹配（与 Core 的
/// <c>TerminateCommand</c> 防复用口径一致，<c>LinuxMonitor.cs:74-81</c>）。
/// </para>
/// </summary>
public static class MonitorProcessSelection
{
    /// <summary>在 <paramref name="rows"/> 里找与 <paramref name="previous"/> 同一行；找不到返回 null。</summary>
    public static ProcessInfo? Resolve(IReadOnlyList<ProcessInfo> rows, ProcessInfo? previous)
    {
        if (previous is null || rows is null || rows.Count == 0) return null;
        foreach (ProcessInfo row in rows)
        {
            if (row.Id == previous.Id &&
                string.Equals(row.StartTime, previous.StartTime, StringComparison.Ordinal))
                return row;
        }
        return null;
    }
}

/// <summary>UI 结束进程的结果（VM 把它翻译成状态条文案）。</summary>
public enum MonitorTerminationOutcome
{
    NothingSelected,
    Refused,
    Cancelled,
    Sent,
    Failed
}
