using ApexShell.Mobile.Platform.Files;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Files;

/// <summary>
/// 文件面板的视图（ContentView）。只做四件事：
/// <list type="number">
/// <item>把尺寸/键盘状态交给 <see cref="SftpPaneLayoutPolicy"/>，据此设置可见性与高度；</item>
/// <item>把点击 → ViewModel 方法（导航、上传、下载、新建、重命名、删除、权限、文本编辑）；</item>
/// <item>所有确认框/选择器都在这一层（<c>DisplayAlert</c> / 平台选择器），
///       ViewModel 只拿到"已经决定好的策略"；</item>
/// <item>生命周期：App 进入后台 → <c>AbortForBackground</c>（iOS 必须，Android 首版同）。</item>
/// </list>
/// <para>
/// 视图会被多个标签复用（T6 的标签栏切换时不重建 ContentView），因此 <see cref="Attach"/>
/// 必须先取消并释放**旧的** lifetime、解绑旧的导出目标，再绑定新的 VM；
/// 同一 VM 重复 Attach 只更新 lifetime，不重复初始化（否则每次切标签都重列目录）。
/// </para>
/// </summary>
public partial class SftpFilesView : ContentView
{
    private CancellationTokenSource? lifetime;
    private SftpFilesViewModel? model;
    private bool initialized;

    public SftpFilesView()
    {
        InitializeComponent();
    }

    /// <summary>由 <see cref="SftpTerminalFilesHost"/> 的宿主页面在标签创建/切换后调用（幂等）。</summary>
    internal void Attach(SftpFilesViewModel viewModel, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        // 旧的 lifetime 一律先取消再释放：否则上一个标签的后台初始化会在新标签上继续跑。
        lifetime?.Cancel();
        lifetime?.Dispose();

        if (!ReferenceEquals(model, viewModel))
        {
            if (model is not null)
            {
                model.ExportTarget = null;
                model.FollowChanged = null;
            }
            model = viewModel;
            BindingContext = viewModel;
            initialized = false;
        }

        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);

        if (model is null) return;   // 仅让可空分析通过：上面的分支保证非 null
        // 延迟导出（iOS）：平台导出器把暂存文件交给 UIDocumentPicker 导出模式；
        // Android 的 MauiExportTarget 永远返回 false，但 Android 不会进入 AwaitingExport 分支。
        model.ExportTarget = new MauiExportTarget();
        ApplyLayout();

        if (initialized) return;
        initialized = true;
        _ = InitializeAsync(lifetime.Token);
    }

    /// <summary>面板被移出布局（标签关闭 / 页面销毁）时调用：取消在途初始化并解绑导出目标。</summary>
    internal void Detach()
    {
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
        if (model is not null) model.ExportTarget = null;
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        if (model is null) return;
        try { await model.InitializeAsync(token).ConfigureAwait(true); }
        catch (OperationCanceledException) { }
        catch (IOException error) { await ShowStatusAsync(error.Message).ConfigureAwait(true); }
    }

    /// <summary>尺寸/键盘变化时调用（页面 <c>SizeChanged</c> 与 T6 的软键盘观察者）。</summary>
    internal void ApplyLayout(double widthDp = 0, bool keyboardVisible = false)
    {
        if (model is null) return;
        if (widthDp > 0) model.PageWidthDp = widthDp;
        model.KeyboardVisible = keyboardVisible;

        bool split = model.Layout == SftpPaneLayout.Split;
        HeightRequest = split ? SftpPaneLayoutPolicy.FilesHeight(Height, 0) : -1;
        IsVisible = split || model.VisibleView == SftpViewMode.Files;
        FilterBar.IsVisible = split || model.PageWidthDp >= 360;
    }

    private CancellationToken Token => lifetime?.Token ?? CancellationToken.None;

    private async void OnUpClicked(object? sender, EventArgs e)
    {
        if (model is null) return;
        await model.UpAsync(Token).ConfigureAwait(true);
    }

    private async void OnRefreshClicked(object? sender, EventArgs e)
    {
        if (model is null) return;
        await model.RefreshAsync(Token).ConfigureAwait(true);
    }

    private async void OnLocationCompleted(object? sender, EventArgs e)
    {
        if (model is null) return;
        await model.NavigateAsync(LocationEntry.Text ?? string.Empty, fromUser: true, Token).ConfigureAwait(true);
    }

    /// <summary>上传入口：平台选择器 → <see cref="IFileSource"/> → VM（同名策略在 VM/对话框里决定）。</summary>
    private async void OnUploadClicked(object? sender, EventArgs e)
    {
        if (model is null) return;
        try
        {
            IFileSource? source = await MauiFilePickers.PickSourceAsync(Token).ConfigureAwait(true);
            if (source is null) return;   // 用户取消，不是错误
            await UploadPickedAsync(source).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await ShowStatusAsync(error.Message).ConfigureAwait(true);
        }
    }

    /// <summary>下载入口：Android 先选目标；iOS 传 <c>null</c>（下载完再导出）。</summary>
    internal async Task DownloadAsync(RemoteEntry entry)
    {
        if (model is null) return;
        SftpFilesViewModel vm = model;
        IFileDestination? destination = null;
        if (!OperatingSystem.IsIOS())
        {
            destination = await MauiExportTarget.PickDestinationForDownloadAsync(entry.Name, Token)
                .ConfigureAwait(true);
            if (destination is null) return;   // 用户取消
        }
        await vm.DownloadAsync(entry, destination, Token).ConfigureAwait(true);
    }

    private async void OnCreateFolderClicked(object? sender, EventArgs e) => await CreateFolderAsync().ConfigureAwait(true);

    private async void OnFiltersClicked(object? sender, EventArgs e)
    {
        if (model is null) return;
        string choice = await Shell.Current.DisplayActionSheet("显示与排序", "取消", null,
            model.ShowHidden ? "隐藏点文件" : "显示隐藏文件",
            "按名称", "按大小", "按修改时间", "反向").ConfigureAwait(true);
        switch (choice)
        {
            case "显示隐藏文件": model.ShowHidden = true; break;
            case "隐藏点文件": model.ShowHidden = false; break;
            case "按名称": model.Sort = SftpSortMode.Name; break;
            case "按大小": model.Sort = SftpSortMode.Size; break;
            case "按修改时间": model.Sort = SftpSortMode.Modified; break;
            case "反向": model.SortDescending = !model.SortDescending; break;
        }
    }

    private async void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not SftpEntryItem row) return;
        FileList.SelectedItem = null;   // 选择只作为"打开"的触发器，不保留选中态
        await OnRowTapped(row.Entry).ConfigureAwait(true);
    }

    /// <summary>选中一行：目录进入，文件打开文本编辑器（或提示"请下载后编辑"）。</summary>
    private async Task OnRowTapped(RemoteEntry entry)
    {
        if (model is null) return;
        if (entry.Directory)
        {
            await model.NavigateAsync(entry.Path, fromUser: true, Token).ConfigureAwait(true);
            return;
        }
        if (!SftpTextDocumentService.CanEdit(entry))
        {
            await ShowStatusAsync("该文件超出文本编辑范围（4 MiB / 二进制），请下载后编辑。").ConfigureAwait(true);
            return;
        }
        SftpFilesViewModel vm = model;   // 局部快照：闭包内不要再读可空字段（也避免被别的标签换掉）
        try
        {
            RemoteDocument document = await vm.OpenTextAsync(entry, Token).ConfigureAwait(true);
            // RemoteEditorPage 没有无参构造、也不注册路由：必须用**实例**推送模态页。
            // 保存委托接收"当前文档"，因为 Core 每次保存都会返回新的 RemoteDocument（新 SHA-256）。
            await Shell.Current.Navigation.PushModalAsync(new RemoteEditorPage(
                document,
                (current, text, token) => vm.SaveTextAsync(current, text, token))).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await ShowStatusAsync(error.Message).ConfigureAwait(true);
        }
    }

    /// <summary>上传：平台选择器给出 <see cref="IFileSource"/>；同名策略由对话框决定。</summary>
    internal async Task UploadPickedAsync(IFileSource source)
    {
        if (model is null) return;
        try
        {
            await model.UploadAsync(source, SftpConflictPolicy.Overwrite, Token).ConfigureAwait(true);
        }
        catch (SftpConflictDetectedException conflict)
        {
            string choice = await Shell.Current.DisplayActionSheet(
                $"远端已存在 {conflict.RemotePath}", "取消", null, "覆盖", "跳过", "重命名")
                .ConfigureAwait(true);
            SftpConflictPolicy policy = choice switch
            {
                "覆盖" => SftpConflictPolicy.Overwrite,
                "跳过" => SftpConflictPolicy.Skip,
                "重命名" => SftpConflictPolicy.Rename,
                _ => SftpConflictPolicy.Skip,
            };
            await model.UploadAsync(source, policy, Token).ConfigureAwait(true);
        }
    }

    /// <summary>新建目录 / 重命名 / 删除 / 权限：全部在这里收确认，服务层不弹任何 UI。</summary>
    internal async Task CreateFolderAsync()
    {
        if (model is null) return;
        string? name = await Shell.Current.DisplayPromptAsync("新建目录", "目录名称").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name)) return;
        await model.CreateFolderAsync(name.Trim(), Token).ConfigureAwait(true);
    }

    internal async Task RenameAsync(RemoteEntry entry)
    {
        if (model is null) return;
        string? name = await Shell.Current.DisplayPromptAsync("重命名", "新名称", initialValue: entry.Name)
            .ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name) || name == entry.Name) return;
        await model.RenameAsync(entry, name.Trim(), Token).ConfigureAwait(true);
    }

    internal async Task DeleteAsync(IReadOnlyList<RemoteEntry> entries)
    {
        if (model is null || entries.Count == 0) return;
        SftpDeletePlan plan = model.PlanDelete(entries);
        bool confirmed = await Shell.Current.DisplayAlert("删除远端项目", plan.Summary(entries.Count), "删除", "取消")
            .ConfigureAwait(true);
        if (!confirmed) return;
        await model.DeleteAsync(entries, Token).ConfigureAwait(true);
    }

    internal async Task SetModeAsync(RemoteEntry entry)
    {
        if (model is null) return;
        string current = SftpPermissions.FromDisplayMode(entry.Mode) ?? "644";
        string? digits = await Shell.Current.DisplayPromptAsync("权限", "三位八进制（例如 644 / 755）",
            initialValue: current, maxLength: 3, keyboard: Keyboard.Numeric).ConfigureAwait(true);
        if (digits is null) return;
        await model.SetModeAsync(entry, digits.Trim(), Token).ConfigureAwait(true);
    }

    private Task ShowStatusAsync(string message) =>
        Shell.Current is { } shell ? shell.DisplayAlert("文件面板", message, "好") : Task.CompletedTask;

    /// <summary>App 生命周期（iOS 切后台必须中止；Android 首版同，T10 换前台服务）。</summary>
    internal void OnBackground(bool background)
    {
        if (background) model?.AbortForBackground();
    }
}
