using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Monitor;

/// <summary>
/// 一个标签的监控 ViewModel。
/// <para>
/// 线程模型（与 T8 的 <c>SftpFilesViewModel</c> 完全一致）：
/// 引擎事件在采样线程触发 → 本类在构造时就把每个回调包成
/// <c>MainThread.BeginInvokeOnMainThread</c> → 只有 UI 线程读写字段；
/// <c>Dispose</c> 用**保存下来的同一委托实例**退订（lambda 每次求值都是新对象，不能 <c>-=</c>）。
/// </para>
/// <para>
/// 进程列表只在 UI 线程读写（<c>source</c> 是 <see cref="List{T}"/>，不是并发集合），
/// 因为唯一写入点是主线程上的 <see cref="Apply"/>。
/// </para>
/// </summary>
public sealed class MonitorViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly MonitorProcessSortKey[] SortKeys =
    [
        MonitorProcessSortKey.Cpu,
        MonitorProcessSortKey.Memory,
        MonitorProcessSortKey.Resident,
        MonitorProcessSortKey.Id,
        MonitorProcessSortKey.Name
    ];

    private readonly MonitorTabSession tab;
    private readonly List<ProcessInfo> source = [];
    private readonly Action<MonitorFrame> onUpdated;
    private readonly Action<string> onBlocked;
    private readonly Action<string> onFailed;

    private string cpuText = "—";
    private string cpuHint = MonitorText.Sampling;
    private string memoryText = "—";
    private string memoryHint = MonitorText.Sampling;
    private string swapText = "—";
    private string swapHint = MonitorText.Sampling;
    private string diskText = "—";
    private string diskHint = MonitorText.Sampling;
    private string downText = "↓ —";
    private string upText = "↑ —";
    private string networkHint = MonitorText.Sampling;
    private string loadText = "—";
    private string uptimeText = "—";
    private string statusText = MonitorText.Sampling;
    private string? blockedText;
    private string filter = string.Empty;
    private string pageText = "";
    private string processCountText = "";
    private int sortIndex;
    private bool descending = true;
    private int pageIndex;
    private bool autoRefresh = true;
    private bool dataSaver;
    private bool isBusy;
    private bool updatingProcesses;
    private ProcessInfo? selectedProcess;
    private MonitorFrame? lastFrame;
    private bool disposed;

    public MonitorViewModel(MonitorTabSession tab, string? unavailableReason)
    {
        this.tab = tab ?? throw new ArgumentNullException(nameof(tab));
        UnavailableReason = unavailableReason;
        blockedText = unavailableReason;

        // 必须在构造时创建并保存：Dispose 要用同一个实例退订。
        onUpdated = frame => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (disposed) return;
            Apply(frame);
        });
        onBlocked = text => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (disposed) return;
            blockedText = text;
            autoRefresh = false;
            StatusText = text;
            Raise(nameof(BlockedText));
            Raise(nameof(SupportsMonitor));
            Raise(nameof(AutoRefresh));
        });
        onFailed = text => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (disposed) return;
            StatusText = "读取失败，请检查 Linux 的 /proc、ps、df 和执行权限。" + text;
        });

        tab.Engine.Updated += onUpdated;
        tab.Engine.Blocked += onBlocked;
        tab.Engine.Failed += onFailed;

        // 复用 LastFrame（页面被复用/切回来时立刻有数据，不闪空白）。
        if (tab.Engine.LastFrame is { } existing) Apply(existing);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>有一个新的趋势点（UI 线程触发，View 直接 Append + Invalidate）。</summary>
    public event Action<MonitorPoint>? PointSampled;

    /// <summary>整帧应用完成（UI 线程触发；View 用它重建挂载点/网卡折叠区）。</summary>
    public event Action<MonitorFrame>? FrameApplied;

    internal MonitorTabSession Tab => tab;

    public string TabId => tab.TabId;

    public string Title => tab.HostName;

    public string? UnavailableReason { get; }

    /// <summary>
    /// 与 <see cref="BlockedText"/> / <c>MonitorEngine.IsExecDisabled</c> **完全自洽**的计算属性：
    /// 初始 <c>EnableExecChannel=true</c> 但运行时收到 Exec 禁用（<c>SshTransport.cs:373</c>）后，
    /// 引擎会把 <c>IsExecDisabled</c> 置 true，本属性随之变 false，不会出现
    /// "BlockedText 说不可用、SupportsMonitor 仍为 true" 的自相矛盾（评审阻断项 2(b)）。
    /// </summary>
    public bool SupportsMonitor => tab.Session.SupportsMonitor && !tab.Engine.IsExecDisabled;

    public string? BlockedText
    {
        get => blockedText;
        private set => Set(ref blockedText, value);
    }

    public ObservableCollection<ProcessInfo> Processes { get; } = [];

    public MonitorHistoryRing History => tab.History;

    public MonitorFrame? LastFrame
    {
        get => lastFrame;
        private set => Set(ref lastFrame, value);
    }

    public string CpuText { get => cpuText; private set => Set(ref cpuText, value); }
    public string CpuHint { get => cpuHint; private set => Set(ref cpuHint, value); }
    public string MemoryText { get => memoryText; private set => Set(ref memoryText, value); }
    public string MemoryHint { get => memoryHint; private set => Set(ref memoryHint, value); }
    public string SwapText { get => swapText; private set => Set(ref swapText, value); }
    public string SwapHint { get => swapHint; private set => Set(ref swapHint, value); }
    public string DiskText { get => diskText; private set => Set(ref diskText, value); }
    public string DiskHint { get => diskHint; private set => Set(ref diskHint, value); }
    public string DownText { get => downText; private set => Set(ref downText, value); }
    public string UpText { get => upText; private set => Set(ref upText, value); }
    public string NetworkHint { get => networkHint; private set => Set(ref networkHint, value); }
    public string LoadText { get => loadText; private set => Set(ref loadText, value); }
    public string UptimeText { get => uptimeText; private set => Set(ref uptimeText, value); }
    public string StatusText { get => statusText; private set => Set(ref statusText, value); }
    public string PageText { get => pageText; private set => Set(ref pageText, value); }
    public string ProcessCountText { get => processCountText; private set => Set(ref processCountText, value); }

    public IReadOnlyList<string> SortOptionLabels { get; } =
        ["CPU", "内存 %", "内存 RSS", "PID", "名称"];

    public string Filter
    {
        get => filter;
        set
        {
            if (!Set(ref filter, value ?? string.Empty)) return;
            pageIndex = 0;
            RefreshRows();
        }
    }

    public int SortIndex
    {
        get => sortIndex;
        set
        {
            if (value < 0 || value >= SortKeys.Length) return;
            if (!Set(ref sortIndex, value)) return;
            pageIndex = 0;
            RefreshRows();
        }
    }

    public bool Descending
    {
        get => descending;
        set
        {
            if (!Set(ref descending, value)) return;
            pageIndex = 0;
            RefreshRows();
        }
    }

    public bool AutoRefresh
    {
        get => autoRefresh;
        set
        {
            if (!Set(ref autoRefresh, value)) return;
            tab.AutoRefreshEnabled = value;
            if (!value)
            {
                tab.Engine.Pause();
                StatusText = $"已暂停自动刷新（点「{MonitorText.Refresh}」手动更新）";
            }
        }
    }

    public bool DataSaver
    {
        get => dataSaver;
        set
        {
            if (!Set(ref dataSaver, value)) return;
            tab.DataSaver = value;
        }
    }

    public bool IsBusy
    {
        get => isBusy;
        private set => Set(ref isBusy, value);
    }

    /// <summary>
    /// 正在重建进程行（<c>Processes.Clear()</c> + 逐行 Add）。
    /// <para>
    /// 期间 <c>CollectionView</c> 会抛一次"空选中"的 <c>SelectionChanged</c>；
    /// View 必须据此忽略该事件，否则用户选中的进程会在 3 秒刷新时被清空（评审阻断项 1(b)）。
    /// 属性值变化会触发 <see cref="PropertyChanged"/>，View 用它做"刷新结束"的同步点。
    /// </para>
    /// </summary>
    public bool IsUpdatingProcesses
    {
        get => updatingProcesses;
        private set => Set(ref updatingProcesses, value);
    }

    public ProcessInfo? SelectedProcess
    {
        get => selectedProcess;
        set
        {
            if (!Set(ref selectedProcess, value)) return;
            Raise(nameof(CanTerminate));
        }
    }

    /// <summary>与桌面一致：只有 PID &gt; 1 才能点"结束进程"（<c>MonitorPanel.xaml.cs:148</c>）。</summary>
    public bool CanTerminate => selectedProcess is { Id: > 1 };

    /// <summary>
    /// 监控视图可见性。切走（含标签被切走）必须立即停表并取消在途请求。
    /// 由 <see cref="MonitorView"/> 的 <c>IsVisible</c> 与页面生命周期调用。
    /// </summary>
    public void SetVisible(bool visible)
    {
        tab.PanelVisible = visible;
        if (!visible) tab.Engine.Pause();
    }

    /// <summary>手动刷新（跳过间隔门控，但仍遵守单飞与 Exec 禁用）。</summary>
    public async Task RefreshAsync(CancellationToken token)
    {
        if (disposed) return;
        IsBusy = true;
        try
        {
            MonitorEngineOutcome outcome = await tab.Engine.RefreshOnceAsync(token).ConfigureAwait(true);
            if (outcome == MonitorEngineOutcome.Blocked) StatusText = MonitorSessionUnavailable.ExecChannelDisabled;
        }
        catch (OperationCanceledException) { }
        finally { IsBusy = false; }
    }

    public void NextPage()
    {
        pageIndex++;
        RefreshRows();
    }

    public void PreviousPage()
    {
        if (pageIndex > 0) pageIndex--;
        RefreshRows();
    }

    /// <summary>
    /// 结束选中进程。二次确认由 View 注入（<paramref name="confirm"/> 返回 false = 用户取消），
    /// 这样 ViewModel 不依赖 MAUI 的 <c>DisplayAlert</c>，可在测试里替换。
    /// </summary>
    public async Task<MonitorTerminationOutcome> TerminateSelectedAsync(
        Func<MonitorTerminationRequest, Task<bool>> confirm,
        CancellationToken token)
    {
        if (disposed) return MonitorTerminationOutcome.NothingSelected;
        if (selectedProcess is not { } row) return MonitorTerminationOutcome.NothingSelected;
        ArgumentNullException.ThrowIfNull(confirm);

        MonitorTerminationRequest request;
        try
        {
            request = MonitorProcessTermination.Validate(Title, row);
        }
        catch (MonitorTerminationRefusedException error)
        {
            StatusText = error.Message;
            return MonitorTerminationOutcome.Refused;
        }

        if (!await confirm(request).ConfigureAwait(true)) return MonitorTerminationOutcome.Cancelled;

        IsBusy = true;
        try
        {
            await tab.Session.TerminateAsync(row, token).ConfigureAwait(true);
            StatusText = $"已向 {request.Name}（PID {request.Id}）发出 SIGTERM，请稍后确认退出状态。";
            await tab.Engine.RefreshOnceAsync(token).ConfigureAwait(true);
            return MonitorTerminationOutcome.Sent;
        }
        catch (OperationCanceledException)
        {
            return MonitorTerminationOutcome.Cancelled;
        }
        catch (ArgumentException error)
        {
            // Core 的 LinuxMonitor.TerminateCommand 在 lstart 不一致时抛 ArgumentException（LinuxMonitor.cs:74-81）。
            StatusText = "进程已变化（PID 可能被复用），已拒绝终止。请刷新列表后重试。" + error.Message;
            return MonitorTerminationOutcome.Failed;
        }
        catch (Exception error)
        {
            StatusText = "无法结束进程。" + error.Message;
            return MonitorTerminationOutcome.Failed;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(MonitorFrame frame)
    {
        if (disposed) return;

        LastFrame = frame;
        CpuText = MonitorText.Percent(frame.CpuPercent);
        CpuHint = frame.CpuPercent is null ? MonitorText.Sampling : MonitorText.AllCores;
        MemoryText = MonitorText.Percent(frame.MemoryPercent);
        MemoryHint = MonitorText.Bytes(frame.MemoryUsed) + " / " + MonitorText.Bytes(frame.MemoryTotal);
        SwapText = frame.SwapTotal > 0 ? MonitorText.Percent(frame.SwapPercent) : MonitorText.SwapDisabled;
        SwapHint = frame.SwapTotal > 0
            ? MonitorText.Bytes(frame.SwapUsed) + " / " + MonitorText.Bytes(frame.SwapTotal)
            : MonitorText.SwapUnavailable;
        DiskText = MonitorText.Percent(frame.RootDiskPercent);
        DiskHint = MonitorText.Bytes(frame.RootDiskUsed) + " / " + MonitorText.Bytes(frame.RootDiskTotal);
        DownText = frame.DownBytesPerSecond is { } down ? "↓ " + MonitorText.Bytes(down) + "/s" : "↓ —";
        UpText = frame.UpBytesPerSecond is { } up ? "↑ " + MonitorText.Bytes(up) + "/s" : "↑ —";
        NetworkHint = frame.DownBytesPerSecond is null ? MonitorText.Sampling : "实时吞吐";
        LoadText = frame.Load;
        UptimeText = MonitorText.Uptime(frame.Uptime);
        ProcessCountText = $"{frame.ProcessCount} 个进程（按 CPU 取前 1000 项）";
        StatusText = $"更新于 {frame.Sampled.ToLocalTime():HH:mm:ss} · {frame.ProcessCount} 个进程";

        source.Clear();
        source.AddRange(frame.Processes);
        RefreshRows();

        FrameApplied?.Invoke(frame);
        // 首帧也要给趋势图：CPU/速率可能为 null（Drawable 会断线），但内存百分比一定有值，
        // 过滤掉首帧会让内存曲线少第一个点（评审优化项 2）。
        PointSampled?.Invoke(MonitorMetrics.Point(frame));
    }

    /// <summary>
    /// 重建当前页的行。
    /// <para>
    /// 三个约束（评审阻断项 1）：
    /// <list type="number">
    /// <item>页大小用 <see cref="MonitorProcessQuery.MobilePageSize"/>（50），不是 1000：
    ///       <c>CollectionView</c> 每 3 秒收到 1000 次 <c>CollectionChanged</c> 会掉帧发热，
    ///       而且进程数 ≤ 1000 时"上一页/下一页"会永远闲置；</item>
    /// <item><c>Clear()</c> 会触发一次"空选中"的 <c>SelectionChanged</c>，因此整个过程包在
    ///       <see cref="IsUpdatingProcesses"/> = true 里，View 据此忽略瞬态通知；</item>
    /// <item>重建后按 <c>(Id, StartTime)</c> 用 <see cref="MonitorProcessSelection.Resolve"/>
    ///       恢复选中；找不到才真正清空（进程已退出或已翻到别的页）。</item>
    /// </list>
    /// </para>
    /// </summary>
    private void RefreshRows()
    {
        ProcessInfo? keep = selectedProcess;

        MonitorProcessQuery query = new(
            Filter: filter,
            Sort: SortKeys[Math.Clamp(sortIndex, 0, SortKeys.Length - 1)],
            Descending: descending,
            PageSize: MonitorProcessQuery.MobilePageSize,
            PageIndex: pageIndex);

        MonitorProcessPage page = MonitorProcessFilter.Apply(source, query);
        pageIndex = page.PageIndex;

        IsUpdatingProcesses = true;
        try
        {
            Processes.Clear();
            foreach (ProcessInfo row in page.Rows) Processes.Add(row);

            // 页内按 (Id, StartTime) 精准恢复；Resolve 只看"当前页"，翻页后旧选中会自然失效。
            // 顺序不可交换：必须在 IsUpdatingProcesses 仍为 true 时就恢复并通知，
            // 否则 View 会在"选中还没恢复"的窗口里把 SelectedItem 设成不在 ItemsSource 的旧实例，
            // 触发一次 SelectionChanged 把 model.SelectedProcess 清空。
            ProcessInfo? restored = MonitorProcessSelection.Resolve(Processes, keep);
            selectedProcess = restored;
            Raise(nameof(SelectedProcess));
            Raise(nameof(CanTerminate));
        }
        finally
        {
            // 最后一步：View 收到本通知后才做最终的 SelectedItem 同步。
            IsUpdatingProcesses = false;
        }

        PageText = $"{page.PageIndex + 1}/{page.PageCount} · {page.Matching} 项";
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string? name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name ?? string.Empty));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        // 用构造时保存的委托实例退订（lambda 无法 -=）。
        tab.Engine.Updated -= onUpdated;
        tab.Engine.Blocked -= onBlocked;
        tab.Engine.Failed -= onFailed;

        PointSampled = null;
        FrameApplied = null;
        PropertyChanged = null;

        // 不 Dispose 会话、不 Dispose 引擎：会话属于终端通道，引擎属于 MonitorTabSessions。
        tab.PanelVisible = false;
    }
}
