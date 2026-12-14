using ApexShell.Mobile.Security;
using Microsoft.Maui.Graphics;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Monitor;

/// <summary>
/// 监控面板（ContentView，不是页面）：由 T9 的 <see cref="MonitorWorkspacePage"/> 宿主，
/// 也可以被 T10 放进 T6 标签页的新分段里（本视图不假设父级是谁）。
/// <para>
/// 复用语义与 T8 的 <c>SftpFilesView.Attach</c> 相同：
/// <see cref="Attach"/> 先拆旧的 lifetime → 换 VM → 重建 lifetime → 载入已有历史；
/// <see cref="Detach"/> 取消在途并退订（标签关闭/视图移出布局时必须调用）。
/// </para>
/// </summary>
public partial class MonitorView : ContentView
{
    private readonly MonitorTrendDrawable cpuTrend = new(MonitorTrendKind.Cpu);
    private readonly MonitorTrendDrawable memoryTrend = new(MonitorTrendKind.Memory);
    private readonly MonitorTrendDrawable networkTrend = new(MonitorTrendKind.NetworkDown);
    private CancellationTokenSource? lifetime;
    private MonitorViewModel? model;
    private bool mountsExpanded;
    private bool interfacesExpanded;

    public MonitorView()
    {
        InitializeComponent();
        CpuTrend.Drawable = cpuTrend;
        MemoryTrend.Drawable = memoryTrend;
        NetworkTrend.Drawable = networkTrend;
        SortPicker.ItemsSource = new List<string> { "CPU", "内存 %", "内存 RSS", "PID", "名称" };
        SortPicker.SelectedIndex = 0;
        DescendingButton.Text = "降序 ↓";
        MountsToggle.Text = MonitorText.Mounts;
        InterfacesToggle.Text = MonitorText.Interfaces;
        FilterEntry.Placeholder = MonitorText.FilterPlaceholder;
        RefreshButton.Text = MonitorText.Refresh;
        TerminateButton.Text = MonitorText.Terminate;
        IsVisibleChanged += (_, _) => model?.SetVisible(IsVisible);
    }

    /// <summary>当前绑定的 ViewModel（未 Attach 时为 null）。</summary>
    internal MonitorViewModel? Model => model;

    /// <summary>
    /// 绑定一个标签的 ViewModel。<paramref name="token"/> 由宿主页面的 lifetime 提供：
    /// 页面销毁/切走时取消，本视图不再响应任何回调。
    /// </summary>
    public void Attach(MonitorViewModel viewModel, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        // 幂等快速路径：同一 VM 且上一轮 lifetime 仍有效（MonitorWorkspacePage 的
        // Open → OnAppearing 会连续调两次 Attach），只同步可见性与按钮，不重复订阅、
        // 不重载历史、不重建趋势图（评审优化项 3）。
        if (ReferenceEquals(model, viewModel) && lifetime is { IsCancellationRequested: false })
        {
            viewModel.SetVisible(IsVisible);
            ApplyBlocked(viewModel);
            UpdateButtons();
            SyncSelection();
            return;
        }

        Detach();

        model = viewModel;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        BindingContext = viewModel;

        viewModel.PropertyChanged += OnModelPropertyChanged;
        viewModel.PointSampled += OnPointSampled;
        viewModel.FrameApplied += OnFrameApplied;

        cpuTrend.Load(viewModel.History.Snapshot());
        memoryTrend.Load(viewModel.History.Snapshot());
        networkTrend.Load(viewModel.History.Snapshot());
        CpuTrend.Invalidate();
        MemoryTrend.Invalidate();
        NetworkTrend.Invalidate();

        viewModel.SetVisible(IsVisible);
        ApplyBlocked(viewModel);
        UpdateButtons();
        SyncSelection();
        if (viewModel.LastFrame is { } lastFrame) OnFrameApplied(lastFrame);
    }

    /// <summary>
    /// 解绑（幂等）。必须在视图被移出布局/标签关闭时调用。
    /// <para>
    /// 除退订与取消 lifetime 外，还要清掉**上一标签的主机明细**（挂载点/网卡行）并复位折叠状态：
    /// 否则视图被复用到另一个标签时，会短暂显示旧主机的挂载路径（评审优化项 3）。
    /// </para>
    /// </summary>
    public void Detach()
    {
        if (model is { } current)
        {
            current.PropertyChanged -= OnModelPropertyChanged;
            current.PointSampled -= OnPointSampled;
            current.FrameApplied -= OnFrameApplied;
            // 视图被移出布局但页面还活着的情况（T10 嵌入模式）：必须停表。
            current.SetVisible(false);
        }

        model = null;
        BindingContext = null;

        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;

        mountsExpanded = false;
        interfacesExpanded = false;
        MountsHost.IsVisible = false;
        InterfacesHost.IsVisible = false;
        MountsHost.Children.Clear();
        InterfacesHost.Children.Clear();
        MountsToggle.Text = MonitorText.Mounts;
        InterfacesToggle.Text = MonitorText.Interfaces;
        ProcessList.SelectedItem = null;
        PageLabel.Text = string.Empty;
        StatusLabel.Text = MonitorText.Sampling;
    }

    /// <summary>
    /// 没有可绑定 VM 时（组合根未注册 / 终端未连接）只显示原因，不启动任何采样。
    /// 页面在 <c>MonitorHostLocator.Current is null</c> 时走这条路径，不抛异常。
    /// </summary>
    public void AttachUnavailable(string reason)
    {
        Detach();
        BlockedBanner.IsVisible = true;
        BlockedLabel.Text = reason;
        ProcessPane.IsEnabled = false;
        StatusLabel.Text = reason;
        TerminateButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
    }

    /// <summary>手机单屏 / 平板侧栏：把"概要在上、进程在下"改成"概要左、进程右"。</summary>
    public void ApplyLayout(MonitorPaneLayout layout, double sidebarWidthDp)
    {
        BodyGrid.RowDefinitions.Clear();
        BodyGrid.ColumnDefinitions.Clear();

        if (layout == MonitorPaneLayout.Split)
        {
            BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Math.Max(240, sidebarWidthDp))));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            Grid.SetRow(SummaryPane, 0);
            Grid.SetColumn(SummaryPane, 0);
            Grid.SetRow(ProcessPane, 0);
            Grid.SetColumn(ProcessPane, 1);

            SummaryPane.MaximumHeightRequest = -1;
            SummaryPane.HeightRequest = -1;
            return;
        }

        BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        Grid.SetRow(SummaryPane, 0);
        Grid.SetColumn(SummaryPane, 0);
        Grid.SetRow(ProcessPane, 1);
        Grid.SetColumn(ProcessPane, 0);

        SummaryPane.MaximumHeightRequest = 360;
        SummaryPane.HeightRequest = -1;
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (model is null) return;
        switch (e.PropertyName)
        {
            case nameof(MonitorViewModel.SelectedProcess):
            case nameof(MonitorViewModel.IsUpdatingProcesses):
                // 刷新结束（IsUpdatingProcesses → false）与选中恢复（SelectedProcess）都在这里
                // 把 CollectionView 的选中项对齐到 VM 的选中项（评审阻断项 1(b)）。
                SyncSelection();
                UpdateButtons();
                break;
            case nameof(MonitorViewModel.CanTerminate):
            case nameof(MonitorViewModel.IsBusy):
                UpdateButtons();
                break;
            case nameof(MonitorViewModel.PageText):
                PageLabel.Text = model.PageText;
                break;
            case nameof(MonitorViewModel.BlockedText):
                ApplyBlocked(model);
                break;
            case nameof(MonitorViewModel.StatusText):
                StatusLabel.Text = model.StatusText;
                break;
            case nameof(MonitorViewModel.Filter):
                if (!string.Equals(FilterEntry.Text, model.Filter, StringComparison.Ordinal))
                    FilterEntry.Text = model.Filter;
                break;
        }
    }

    private void OnPointSampled(MonitorPoint point)
    {
        // ViewModel 已保证在主线程触发；这里再包一层只是防御（例如 T10 复用本视图时）。
        if (lifetime is { IsCancellationRequested: true }) return;
        cpuTrend.Append(point);
        memoryTrend.Append(point);
        networkTrend.Append(point);
        CpuTrend.Invalidate();
        MemoryTrend.Invalidate();
        NetworkTrend.Invalidate();
    }

    private void OnFrameApplied(MonitorFrame frame)
    {
        if (frame is null) return;
        SyncSummary(frame);
        if (mountsExpanded || interfacesExpanded) RebuildDetails(frame);
    }

    private void SyncSummary(MonitorFrame frame)
    {
        CpuValue.Text = MonitorText.Percent(frame.CpuPercent);
        CpuHintLabel.Text = frame.CpuPercent is null ? MonitorText.Sampling : MonitorText.AllCores;
        MemoryValue.Text = MonitorText.Percent(frame.MemoryPercent);
        MemoryHintLabel.Text = MonitorText.Bytes(frame.MemoryUsed) + " / " + MonitorText.Bytes(frame.MemoryTotal);
        SwapValue.Text = frame.SwapTotal > 0 ? MonitorText.Percent(frame.SwapPercent) : MonitorText.SwapDisabled;
        SwapHintLabel.Text = frame.SwapTotal > 0
            ? MonitorText.Bytes(frame.SwapUsed) + " / " + MonitorText.Bytes(frame.SwapTotal)
            : MonitorText.SwapUnavailable;
        DiskValue.Text = MonitorText.Percent(frame.RootDiskPercent);
        DiskHintLabel.Text = MonitorText.Bytes(frame.RootDiskUsed) + " / " + MonitorText.Bytes(frame.RootDiskTotal);
        DownValue.Text = frame.DownBytesPerSecond is { } down ? "↓ " + MonitorText.Bytes(down) + "/s" : "↓ —";
        UpValue.Text = frame.UpBytesPerSecond is { } up ? "↑ " + MonitorText.Bytes(up) + "/s" : "↑ —";
        NetworkHintLabel.Text = frame.DownBytesPerSecond is null ? MonitorText.Sampling : "实时吞吐";
        LoadValue.Text = frame.Load;
        UptimeValue.Text = MonitorText.Uptime(frame.Uptime);
        StatusLabel.Text = model?.StatusText ?? StatusLabel.Text;
    }

    private void RebuildDetails(MonitorFrame frame)
    {
        if (mountsExpanded)
        {
            MountsHost.Children.Clear();
            int shown = 0;
            foreach (MonitorMountUsage mount in frame.Mounts)
            {
                if (shown++ >= 24) break;
                MountsHost.Children.Add(Detail(
                    $"{mount.Name}   {MonitorText.Percent(mount.UsedPercent)}   " +
                    $"{MonitorText.Bytes(Math.Max(0, mount.Capacity - mount.Free))} / {MonitorText.Bytes(mount.Capacity)}"));
            }
            if (shown == 0) MountsHost.Children.Add(Detail(MonitorText.NoMounts));
        }

        if (interfacesExpanded)
        {
            InterfacesHost.Children.Clear();
            int shown = 0;
            foreach (MonitorInterfaceRate card in frame.Interfaces)
            {
                if (shown++ >= 24) break;
                string rates = card.DownBytesPerSecond is null
                    ? "速率采样中"
                    : "↓ " + MonitorText.Bytes(card.DownBytesPerSecond.Value) + "/s  ↑ " +
                      MonitorText.Bytes(card.UpBytesPerSecond ?? 0) + "/s";
                InterfacesHost.Children.Add(Detail(
                    $"{card.Name}   {rates}   Σ {MonitorText.Bytes(card.Received)} / {MonitorText.Bytes(card.Sent)}"));
            }
            if (shown == 0) InterfacesHost.Children.Add(Detail(MonitorText.NoInterfaces));
        }
    }

    private static Label Detail(string text) => new()
    {
        Text = text,
        FontSize = 11,
        TextColor = Color.FromArgb("#9FB3C8"),
        LineBreakMode = LineBreakMode.TailTruncation
    };

    private void ApplyBlocked(MonitorViewModel viewModel)
    {
        bool blocked = !string.IsNullOrWhiteSpace(viewModel.BlockedText);
        BlockedBanner.IsVisible = blocked;
        BlockedLabel.Text = viewModel.BlockedText ?? string.Empty;
        ProcessPane.IsEnabled = !blocked;
    }

    private void UpdateButtons()
    {
        if (model is null)
        {
            TerminateButton.IsEnabled = false;
            return;
        }

        TerminateButton.IsEnabled = model.CanTerminate && !model.IsBusy;
        RefreshButton.IsEnabled = !model.IsBusy;
        PreviousButton.IsEnabled = !model.IsBusy;
        NextButton.IsEnabled = !model.IsBusy;
        DescendingButton.Text = model.Descending ? "降序 ↓" : "升序 ↑";
    }

    private async void MountsClicked(object sender, EventArgs e)
    {
        mountsExpanded = !mountsExpanded;
        MountsHost.IsVisible = mountsExpanded;
        MountsToggle.Text = mountsExpanded ? MonitorText.Mounts + "  ▾" : MonitorText.Mounts + "  ▸";
        if (mountsExpanded && model?.LastFrame is { } frame) RebuildDetails(frame);
        await Task.CompletedTask;
    }

    private async void InterfacesClicked(object sender, EventArgs e)
    {
        interfacesExpanded = !interfacesExpanded;
        InterfacesHost.IsVisible = interfacesExpanded;
        InterfacesToggle.Text = interfacesExpanded ? MonitorText.Interfaces + "  ▾" : MonitorText.Interfaces + "  ▸";
        if (interfacesExpanded && model?.LastFrame is { } frame) RebuildDetails(frame);
        await Task.CompletedTask;
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (model is null) return;
        if (!string.Equals(model.Filter, e.NewTextValue ?? string.Empty, StringComparison.Ordinal))
            model.Filter = e.NewTextValue ?? string.Empty;
    }

    private void SortChanged(object sender, EventArgs e)
    {
        if (model is null) return;
        if (SortPicker.SelectedIndex >= 0) model.SortIndex = SortPicker.SelectedIndex;
    }

    private void DescendingClicked(object sender, EventArgs e)
    {
        if (model is null) return;
        model.Descending = !model.Descending;
    }

    private void PreviousClicked(object sender, EventArgs e)
    {
        model?.PreviousPage();
        PageLabel.Text = model?.PageText ?? string.Empty;
    }

    private void NextClicked(object sender, EventArgs e)
    {
        model?.NextPage();
        PageLabel.Text = model?.PageText ?? string.Empty;
    }

    private async void RefreshClicked(object sender, EventArgs e)
    {
        if (model is null) return;
        if (lifetime is null) return;
        await model.RefreshAsync(lifetime.Token);
    }

    private void ProcessSelected(object sender, SelectionChangedEventArgs e)
    {
        if (model is null) return;

        // Processes.Clear() 会让 CollectionView 抛一次"空选中"。刷新期间一律忽略，
        // 否则用户选中准备结束的进程会被每 3 秒一次的刷新清空（评审阻断项 1(b)）。
        if (model.IsUpdatingProcesses) return;

        ProcessInfo? picked = e.CurrentSelection.FirstOrDefault() as ProcessInfo;
        // SyncSelection 回写会再次触发本事件：同引用直接返回，避免无意义的 Set/刷新按钮。
        if (ReferenceEquals(picked, model.SelectedProcess)) return;

        model.SelectedProcess = picked;
        UpdateButtons();
    }

    /// <summary>把 <see cref="CollectionView.SelectedItem"/> 对齐到 VM 的选中项（幂等）。</summary>
    private void SyncSelection()
    {
        if (model is null) return;
        ProcessInfo? wanted = model.SelectedProcess;
        if (ReferenceEquals(ProcessList.SelectedItem, wanted)) return;
        ProcessList.SelectedItem = wanted;
    }

    /// <summary>
    /// 结束进程：二次确认带主机名/进程名/PID（文案来自 <see cref="MonitorProcessTermination.ConfirmText"/>），
    /// PID ≤ 1 已在 ViewModel 的 <see cref="MonitorProcessTermination.Validate"/> 处被拒绝。
    /// </summary>
    private async void TerminateClicked(object sender, EventArgs e)
    {
        if (model is null || lifetime is null) return;
        if (Window?.Page is not Page page) return;

        MonitorTerminationOutcome outcome = await model.TerminateSelectedAsync(
            async request => await page.DisplayAlert(
                MonitorText.ConfirmTitle,
                MonitorProcessTermination.ConfirmText(request),
                MonitorText.ConfirmAccept,
                MonitorText.ConfirmCancel).ConfigureAwait(true),
            lifetime.Token);

        if (outcome == MonitorTerminationOutcome.Sent) PageLabel.Text = model.PageText;
        UpdateButtons();
    }
}
