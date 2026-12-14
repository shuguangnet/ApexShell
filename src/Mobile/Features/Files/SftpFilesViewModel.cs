using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Files;

/// <summary>
/// 列表行的展示项。<see cref="RemoteEntry"/>（`src/Core/RemoteFiles.cs:6`）只有
/// `Name/Path/Directory/SymbolicLink/Size/ModifiedUtc/Mode/Owner`，**没有**现成的
/// 大小/时间文案 —— 直接在 XAML 绑 `SizeText` 会得到空字符串。
/// 这里按桌面 `SessionPane.Files.cs:530-553` 的 `FileRow` 口径补齐只读展示属性，
/// 逻辑判断一律回到 <see cref="Entry"/>。
/// </summary>
public sealed class SftpEntryItem(RemoteEntry entry)
{
    public RemoteEntry Entry { get; } = entry;

    public string Name => Entry.Name;

    public bool IsDirectory => Entry.Directory;

    public bool IsLink => Entry.SymbolicLink;

    public string SizeText => Entry.Directory ? "" : Entry.Size switch
    {
        < 1024 => $"{Entry.Size} B",
        < 1048576 => $"{Entry.Size / 1024d:0.#} KiB",
        < 1073741824 => $"{Entry.Size / 1048576d:0.#} MiB",
        _ => $"{Entry.Size / 1073741824d:0.##} GiB",
    };

    /// <summary>权限位（来自 <c>ListAsync</c> 的 <c>Mode</c>，10 字符 <c>drwxr-xr-x</c>）。</summary>
    public string ModeText => Entry.Mode;

    public string ModifiedText => Entry.ModifiedUtc.ToLocalTime().ToString("yyyy/M/d HH:mm");
}

/// <summary>
/// 文件面板的 ViewModel。**决策全部在 <c>MobileSecurity</c>**，这里只做三件事：
/// 事件 → 主线程、状态 → 属性、命令 → 服务调用。
/// <para>
/// 与终端页的关系由 <see cref="SftpTerminalFilesHost"/> 维护：
/// 面板的 <see cref="ISftpDirectoryNavigator"/> 就是 T7 <c>TerminalSyncBinding.Navigator</c>，
/// 因此"用户在终端里 cd" 会经协同器 → <c>NavigateAsync(Terminal)</c> → 本 VM 刷新列表；
/// "用户点目录" 会经本 VM → <c>NavigateAsync(User)</c> → 协同器 → 终端 cd。
/// </para>
/// <para>
/// 线程：<see cref="SftpDirectoryNavigator"/>/<see cref="SftpTransferQueue"/> 的事件可能来自
/// 任意线程（Core 的续接线程、宿主泵线程）。四个订阅都在构造函数里创建并保存为字段，
/// 统一"切主线程 + disposed 守卫"，<see cref="Dispose"/> 时用**同一委托实例**退订。
/// </para>
/// </summary>
public sealed class SftpFilesViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SftpDirectoryNavigator navigator;
    private readonly SftpTransferQueue queue;
    private readonly SftpTextDocumentService text;
    private readonly SftpFileOperations operations;
    private readonly ServerProfile server;

    // 事件处理器保存为字段：Dispose 必须用同一实例退订（lambda 每次求值都是新对象）。
    private readonly Action<SftpDirectoryView> navigatorChanged;
    private readonly Action<SftpTransferItem> transferAdded;
    private readonly Action<SftpTransferItem> interruptedByBackground;
    private readonly Action<SftpTransferItem> readyToExport;

    private string statusText = "";
    private bool followTerminal = true;
    private bool followFiles = true;
    private bool panelOpen;
    private SftpViewMode viewMode = SftpViewMode.Terminal;
    private SftpListingOptions options = new();
    private bool disposed;

    public SftpFilesViewModel(
        ServerProfile server,
        SftpDirectoryNavigator navigator,
        SftpTransferQueue queue,
        SftpTextDocumentService text,
        SftpFileOperations operations)
    {
        this.server = server;
        this.navigator = navigator;
        this.queue = queue;
        this.text = text;
        this.operations = operations;

        navigatorChanged = view => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (disposed) return;
            Apply(view);
        });
        transferAdded = item => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (disposed) return;
            Transfers.Add(item);
            Raise(nameof(PendingCount));
        });
        interruptedByBackground = item => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (disposed) return;
            StatusText = $"iOS 已暂停后台传输：{item.DisplayName}。返回应用后可重新加入队列。";
        });
        // 延迟导出（iOS）：必须回到 UI 线程再弹系统选择器；导出成功/取消都会释放暂存。
        readyToExport = item => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (disposed) return;
            _ = ExportStagedAsync(item);
        });

        navigator.Changed += navigatorChanged;
        queue.Added += transferAdded;
        queue.InterruptedByBackground += interruptedByBackground;
        queue.ReadyToExport += readyToExport;
    }

    public string TabId => navigator.TabId;

    /// <summary>列表行（展示项；`Entry` 是真实条目）。</summary>
    public ObservableCollection<SftpEntryItem> Entries { get; } = [];

    public ObservableCollection<SftpTransferItem> Transfers { get; } = [];

    public string Title => server.Name;

    public string? Path => navigator.CurrentDirectory;

    public string? Home => navigator.HomeDirectory;

    public string Location { get; private set; } = "";

    public string StatusText
    {
        get => statusText;
        internal set => Set(ref statusText, value);
    }

    public string CountText => navigator.CurrentDirectory is null
        ? ""
        : $"{navigator.VisibleCount} / {navigator.TotalCount} 项";

    public bool ShowHidden
    {
        get => options.ShowHidden;
        set => SetOptions(options with { ShowHidden = value });
    }

    public SftpSortMode Sort
    {
        get => options.Sort;
        set => SetOptions(options with { Sort = value });
    }

    public bool SortDescending
    {
        get => options.Descending;
        set => SetOptions(options with { Descending = value });
    }

    public string Filter
    {
        get => options.Filter;
        set => SetOptions(options with { Filter = value ?? string.Empty });
    }

    public bool FollowTerminal
    {
        get => followTerminal;
        set { if (Set(ref followTerminal, value)) PushFollow(); }
    }

    public bool FollowFiles
    {
        get => followFiles;
        set { if (Set(ref followFiles, value)) PushFollow(); }
    }

    public bool PanelOpen
    {
        get => panelOpen;
        set { if (Set(ref panelOpen, value)) Raise(nameof(Layout)); }
    }

    public SftpViewMode ViewMode
    {
        get => viewMode;
        set { if (Set(ref viewMode, value)) Raise(nameof(Layout)); }
    }

    public SftpPaneLayout Layout => SftpPaneLayoutPolicy.Decide(PageWidthDp, KeyboardVisible);

    public SftpViewMode VisibleView => SftpPaneLayoutPolicy.Visible(Layout, viewMode, panelOpen, KeyboardVisible);

    public int PendingCount => queue.PendingCount;

    /// <summary>由页面在 <c>SizeChanged</c> / 键盘事件里写入（纯数据，逻辑在策略类）。</summary>
    public double PageWidthDp { get; set; }

    public bool KeyboardVisible { get; set; }

    /// <summary>联动开关变化 → 协同器（T7 的 <c>SetFollow</c> 两个独立开关）。</summary>
    public Action<bool, bool>? FollowChanged { get; set; }

    /// <summary>
    /// 延迟导出目标（iOS 由页面注入 `MauiExportTarget`；Android 不需要，因为下载前已选好目标）。
    /// <c>null</c> 时队列会**释放暂存并放弃导出**，绝不把明文留在私有目录里无人处理。
    /// </summary>
    public ISftpExportTarget? ExportTarget { get; set; }

    /// <summary>面板首次显示时调用（幂等）：打开控制通道 + 列初始目录。</summary>
    public async Task InitializeAsync(CancellationToken token)
    {
        if (!await navigator.OpenAsync(token).ConfigureAwait(true))
        {
            StatusText = navigator.LastFailure?.Message ?? "无法打开文件面板。";
            return;
        }
        await NavigateAsync("~", fromUser: false, token).ConfigureAwait(true);
    }

    /// <summary>用户点目录 / 输入路径 / 点上级 / 刷新。</summary>
    public async Task NavigateAsync(string path, bool fromUser, CancellationToken token)
    {
        SftpNavigationOrigin origin = fromUser ? SftpNavigationOrigin.User : SftpNavigationOrigin.Terminal;
        bool moved = await navigator.NavigateAsync(path, origin, token).ConfigureAwait(true);
        if (!moved) StatusText = navigator.LastFailure?.Message ?? "目录不可达。";
    }

    public Task UpAsync(CancellationToken token) =>
        Path is null ? Task.CompletedTask : NavigateAsync(RemoteFiles.Parent(Path), fromUser: true, token);

    public Task RefreshAsync(CancellationToken token) => navigator.RefreshAsync(token);

    public void SetOptions(SftpListingOptions updated)
    {
        options = updated;
        navigator.SetOptions(updated);
        Raise(nameof(ShowHidden));
        Raise(nameof(Sort));
        Raise(nameof(SortDescending));
        Raise(nameof(Filter));
        Raise(nameof(CountText));
    }

    /// <summary>从平台选择器上传（<paramref name="source"/> 由 SAF / DocumentPicker 适配）。</summary>
    public async Task UploadAsync(IFileSource source, SftpConflictPolicy policy, CancellationToken token)
    {
        try
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(source, Path ?? "/", null, policy, token)
                .ConfigureAwait(true);
            StatusText = item.State == SftpTransferState.Canceled ? "已跳过同名文件。" : "已加入传输队列。";
            await queue.PumpAsync(token).ConfigureAwait(true);
            Raise(nameof(PendingCount));
            if (item.State == SftpTransferState.Completed) await navigator.RefreshAsync(token).ConfigureAwait(true);
        }
        catch (SftpConflictDetectedException conflict)
        {
            StatusText = $"远端已存在同名文件：{conflict.RemotePath}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StagingException)
        {
            StatusText = error.Message;
        }
    }

    /// <summary>下载到用户刚选好的目标（先选目标，再下载，避免白下载一次）。</summary>
    public async Task DownloadAsync(RemoteEntry entry, IFileDestination? destination, CancellationToken token)
    {
        try
        {
            SftpTransferItem item = await queue.EnqueueDownloadAsync(entry, destination, token).ConfigureAwait(true);
            StatusText = "已加入传输队列。";
            await queue.PumpAsync(token).ConfigureAwait(true);
            StatusText = item.State switch
            {
                SftpTransferState.Completed when item.AwaitingExport => "已下载到私有暂存，正在等待选择保存位置…",
                SftpTransferState.Completed => $"已导出到 {destination?.DisplayName ?? item.DisplayName}。",
                SftpTransferState.Canceled => "下载已取消，暂存文件已清理。",
                _ => item.Failure ?? "下载失败。",
            };
            Raise(nameof(PendingCount));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StagingException)
        {
            StatusText = error.Message;
        }
    }

    /// <summary>
    /// 延迟导出（iOS）：交给平台导出器；无论成功/取消都会释放暂存。
    /// 未配置导出器时直接放弃并释放（宁可失败也不留明文）。
    /// </summary>
    private async Task ExportStagedAsync(SftpTransferItem item)
    {
        if (disposed) return;
        if (ExportTarget is null)
        {
            queue.AbortExport(item);
            StatusText = "未配置导出目标，已清理暂存文件。";
            return;
        }
        bool exported = await queue.ExportStagedAsync(item, ExportTarget, CancellationToken.None)
            .ConfigureAwait(true);
        if (disposed) return;
        StatusText = exported ? "已导出到所选位置。" : "导出已取消，暂存文件已清理。";
    }

    public async Task CreateFolderAsync(string name, CancellationToken token)
    {
        try
        {
            string path = await operations.CreateDirectoryAsync(Path ?? "/", name, token).ConfigureAwait(true);
            StatusText = $"已创建 {path}";
            await navigator.RefreshAsync(token).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText = error.Message;
        }
    }

    public async Task RenameAsync(RemoteEntry entry, string name, CancellationToken token)
    {
        try
        {
            string path = await operations.RenameAsync(entry, name, token).ConfigureAwait(true);
            StatusText = $"已重命名为 {path}";
            await navigator.RefreshAsync(token).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText = error.Message;
        }
    }

    /// <summary>删除前先给 UI 一份计划（<c>PlanDelete.Summary</c> 用于确认框文案）。</summary>
    public SftpDeletePlan PlanDelete(IEnumerable<RemoteEntry> entries) => SftpFileOperations.PlanDelete(entries);

    public async Task DeleteAsync(IReadOnlyList<RemoteEntry> entries, CancellationToken token)
    {
        try
        {
            SftpDeleteResult result = await operations.DeleteAsync(entries, token).ConfigureAwait(true);
            StatusText = result.AllRemoved
                ? $"已删除 {result.Removed} 项"
                : $"已删除 {result.Removed} 项；{result.Failures.Count} 项失败：{result.Failures[0].Reason}";
            await navigator.RefreshAsync(token).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText = error.Message;
        }
    }

    public async Task SetModeAsync(RemoteEntry entry, string digits, CancellationToken token)
    {
        try
        {
            await operations.SetModeAsync(entry, digits, token).ConfigureAwait(true);
            StatusText = $"权限已改为 {digits}";
            await navigator.RefreshAsync(token).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText = error.Message;
        }
    }

    public Task<RemoteDocument> OpenTextAsync(RemoteEntry entry, CancellationToken token) =>
        text.OpenAsync(entry, server.Encoding, token);

    /// <summary>
    /// 保存写回。**必须返回 Core 给的新的 <see cref="RemoteDocument"/>**：
    /// <c>RemoteFiles.Editing.cs:95</c> 会返回带**新 SHA-256 与新文本**的文档，
    /// 编辑器若继续用打开时的旧 SHA-256，第二次保存必然被 Core 判为"文件已被他人修改"
    /// （`RemoteFiles.Editing.cs:90-92`）。
    /// </summary>
    public async Task<RemoteDocument> SaveTextAsync(RemoteDocument document, string content, CancellationToken token)
    {
        try
        {
            RemoteDocument saved = await text.SaveAsync(document, content, token).ConfigureAwait(true);
            StatusText = "已保存到服务器";
            await navigator.RefreshAsync(token).ConfigureAwait(true);
            return saved;
        }
        catch (IOException error)
        {
            // 保留编辑内容，提示用户在冲突后合并（Core 的文案已含"未覆盖"）。
            StatusText = error.Message;
            throw;
        }
    }

    public void CancelTransfer(SftpTransferItem item) => queue.Cancel(item);

    /// <summary>宿主在 App 生命周期里调用（iOS 必须调用，Android 首版同样调用）。</summary>
    public void AbortForBackground() => queue.AbortForBackground();

    private void Apply(SftpDirectoryView view)
    {
        Location = view.Path ?? "";
        Entries.Clear();
        foreach (RemoteEntry entry in view.Entries) Entries.Add(new SftpEntryItem(entry));
        Raise(nameof(Path));
        Raise(nameof(Home));
        Raise(nameof(Location));
        Raise(nameof(CountText));
        if (view.Failure is { } failure && failure.Kind != SftpNavigationFailureKind.Canceled)
            StatusText = failure.Message;
        else if (view.Path is not null)
            StatusText = $"{view.Entries.Count} / {view.Total} 项";
    }

    private void PushFollow() => FollowChanged?.Invoke(followTerminal, followFiles);

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        // 用构造时的同一委托实例退订；否则队列/导航器会持有 VM 直到标签关闭。
        navigator.Changed -= navigatorChanged;
        queue.Added -= transferAdded;
        queue.InterruptedByBackground -= interruptedByBackground;
        queue.ReadyToExport -= readyToExport;

        ExportTarget = null;
        FollowChanged = null;
        navigator.Dispose();
        queue.Dispose();
    }
}
