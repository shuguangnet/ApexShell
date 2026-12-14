// src/Mobile/Pages/TerminalPage.xaml.cs（新增，节选：装配/手势/键盘/粘滞键/长按）
using System.Globalization;
using ApexShell.Mobile.Platform;
using ApexShell.Mobile.Security;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Dispatching;

namespace ApexShell.Mobile.Pages;

public partial class TerminalPage : ContentPage
{
    private readonly TerminalFontScalePolicy fontScale;
    private readonly TerminalKeyBindingEngine keys;
    private readonly IDispatcherTimer ticker;
    // §0.6 F6-8：移动端必须显式覆盖 T5 的默认值（RightClick=0 会让长按无反应）。
    private readonly TerminalAppearance mobileAppearance = new(
        Theme: 0, Font: "DejaVu Sans Mono", Size: 14, Opacity: 100, Image: null,
        CursorBlink: true, Scrollback: 6000, RightClick: 4, CopyOnSelect: false,
        MiddleClick: 0, DoubleCtrl: false, AltHistory: false);
    private readonly CancellationTokenSource lifetime = new();
    private TerminalAppearance appearance;
    private TerminalTabHost? host;
    private IDispatcherTimer? longPress;
    private IDispatcherTimer? statusTimer;

    public TerminalPage()
    {
        InitializeComponent();
        appearance = mobileAppearance;
        fontScale = new TerminalFontScalePolicy(new MauiPreferenceStore());
        appearance = appearance with { Size = fontScale.Size };
        // DECCKM 的读取器：控制器没有 View 属性，必须经 host 的活跃 runtime 取。
        keys = new TerminalKeyBindingEngine(new TerminalKeyEncoder(), () => ActiveCursorKeys);

        // ── 双指缩放：捏合只改字号，不改终端内容（§1.6）───────────────────────
        var pinch = new PinchGestureRecognizer();
        pinch.PinchUpdated += OnPinchUpdated;
        TerminalHost.GestureRecognizers.Add(pinch);

        // ── 应用内长按（与 terminal.js 的 contextmenu 双通道，见 §2.6）────────
        var pointer = new PointerGestureRecognizer();
        pointer.PointerPressed += OnTerminalPointerPressed;
        pointer.PointerReleased += OnTerminalPointerReleased;
        TerminalHost.GestureRecognizers.Add(pointer);

        // ── 粘滞键自动复位：500ms 一次，纯状态机 ─────────────────────────────
        ticker = Dispatcher.CreateTimer();
        ticker.Interval = TimeSpan.FromMilliseconds(500);
        ticker.Tick += (_, _) =>
        {
            if (keys.Modifiers.Tick(Environment.TickCount64)) RefreshModifierIndicator();
        };
        ticker.Start();

        Toolbar.Bind(this);
        RefreshFontBadge(fontScale.Size);   // SetFontBadge 的参数是 string，页面统一经 RefreshFontBadge 格式化
    }

    /// <summary>粘滞键状态（工具栏直接读它上色，不复制状态）。</summary>
    internal ModifierLockState Modifiers => keys.Modifiers;

    /// <summary>当前活跃控制器（无标签/未装配时为 null）。</summary>
    internal TerminalSessionController? Controller => host?.ActiveRuntime?.Controller;

    /// <summary>
    /// 当前活跃视图。**注意**：T5 的 <c>TerminalSessionController</c> 没有公开 <c>View</c> 属性
    /// （只有构造时传入的 <c>TerminalViewSlot</c>），所以一律从 runtime 的 <c>Slot.View</c> 取。
    /// </summary>
    internal ITerminalView? ActiveView => host?.ActiveRuntime?.Slot.View;

    /// <summary>当前活跃标签的 UI 命令路由（长按菜单用）。</summary>
    internal TerminalUiCommandRouter? ActiveRouter => host?.ActiveRouter;

    /// <summary>T11 C-02：暴露终端渲染容器给页面装配根。</summary>
    internal Layout HostContainer => TerminalHost;

    internal Action<string, TerminalSessionController, TerminalUiCommandRouter>? SyncAttach { get; set; }
    internal Action<string?>? SyncActive { get; set; }
    internal Action<string>? SyncDetach { get; set; }

    private bool ActiveCursorKeys => Controller?.ApplicationCursorKeys == true;

    /// <summary>DI 注入后调用一次：绑定标签栏、状态门面与事件钩子。</summary>
    internal void Attach(TerminalTabHost tabHost)
    {
        ArgumentNullException.ThrowIfNull(tabHost);
        host = tabHost;
        Tabs.Bind(tabHost, CloseTabRequestedAsync);
        tabHost.Tabs.Changed += OnTabsChanged;
        // 状态条与三个面板走极薄门面（§1.7.4）：MauiTerminalUiHost 不持有页面控件。
        TerminalStatusBus.Published += OnStatusPublished;
        TerminalPanels.CommandRequested += OnCommandRequested;
        TerminalPanels.HistoryRequested += OnHistoryRequested;
        TerminalPanels.SettingsRequested += OnSettingsRequested;
        // T7/T8/T9 的钩子：T6 只转发，不消费。
        tabHost.WorkingDirectoryChanged += (tabId, path) => _ = OnWorkingDirectoryAsync(tabId, path);
        tabHost.PromptPathChanged += (tabId, user, path) => _ = OnPromptPathAsync(tabId, user, path);
        tabHost.SyncAttach = (tabId, controller, router) => SyncAttach?.Invoke(tabId, controller, router);
        tabHost.SyncDetach = tabId => SyncDetach?.Invoke(tabId);
    }

    private void OnStatusPublished(string message) =>
        MainThread.BeginInvokeOnMainThread(() => _ = ShowStatusAsync(message));

    private void OnCommandRequested() => _ = ShowCommandPanelAsync();

    private void OnHistoryRequested() => _ = ShowHistoryPanelAsync();

    private void OnSettingsRequested() => _ = ShowSettingsPanelAsync();

    private void OnTabsChanged(TerminalTabChange change) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Tabs.Refresh();
            if (change.Kind == TerminalTabChangeKind.Activated) RefreshModifierIndicator();
            SyncActive?.Invoke(host?.Tabs.ActiveId);
        });

    private Task CloseTabRequestedAsync(string tabId) =>
        host is null ? Task.CompletedTask : host.CloseTabAsync(tabId, lifetime.Token);

    private static Task OnWorkingDirectoryAsync(string tabId, string path) => Task.CompletedTask;
    private static Task OnPromptPathAsync(string tabId, string user, string path) => Task.CompletedTask;

    // ── 双指缩放（§1.6）──────────────────────────────────────────────────
    private void OnPinchUpdated(object? sender, PinchGestureUpdatedEventArgs e)
    {
        long now = Environment.TickCount64;
        switch (e.Status)
        {
            case GestureStatus.Started:
                HapticFeedback.Default.Perform(HapticFeedbackType.Click);
                break;
            case GestureStatus.Running:
                if (fontScale.TryPinch(e.Scale, now, out double target))
                {
                    HapticFeedback.Default.Perform(HapticFeedbackType.Click);
                    RefreshFontBadge(target);
                }
                break;
            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                _ = SettleFontAsync();
                break;
        }
    }

    private async Task SettleFontAsync()
    {
        // 手指抬起时可能还差几十毫秒才静默，补一次等待再提交。
        await Task.Delay((int)TerminalFontScalePolicy.SettleDelayMs).ConfigureAwait(true);
        if (!fontScale.TrySettle(Environment.TickCount64, out double size)) return;
        await ApplyFontToAllAsync(size).ConfigureAwait(true);
        RefreshFontBadge(size);
    }

    /// <summary>把字号应用到**所有已创建**的标签（字号是全局设置；未创建的视图在创建时用最新外观）。</summary>
    private async Task ApplyFontToAllAsync(double size)
    {
        appearance = appearance with { Size = size };
        foreach (TerminalTabRuntime runtime in host?.Runtimes ?? Array.Empty<TerminalTabRuntime>())
        {
            try { await runtime.Controller.ConfigureAsync(appearance, null, lifetime.Token).ConfigureAwait(true); }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { }
        }
    }

    // ── 三个面板（§1.7.4 的最小骨架；数据来自 TabHost.CommandLibrary 与 fontScale）──
    private async Task ShowCommandPanelAsync()
    {
        if (Controller is not { } controller) return;
        string? command = await DisplayPromptAsync(
            T("命令输入"), T("发送到当前会话（自动追加回车）"), T("执行"), T("取消"),
            null, TerminalCommandPolicy.MaxCommandCharacters, Keyboard.Text, "").ConfigureAwait(true);
        if (string.IsNullOrEmpty(command)) return;
        var dispatcher = new TerminalCommandDispatcher((text, token) => controller.SendTextAsync(text, token));
        if (!await dispatcher.ExecuteAsync(command, appendReturn: true, lifetime.Token).ConfigureAwait(true))
            await ShowStatusAsync(T("命令为空或包含不可发送的控制字符。")).ConfigureAwait(true);
    }

    private async Task ShowHistoryPanelAsync()
    {
        if (host is null || Controller is not { } controller) return;
        IReadOnlyList<string> history = host.CommandLibrary.History;
        if (history.Count == 0)
        {
            await ShowStatusAsync(T("没有命令历史。")).ConfigureAwait(true);
            return;
        }
        string[] buttons = history.Take(25).ToArray();
        string? choice = await DisplayActionSheet(T("命令历史"), T("取消"), null, buttons).ConfigureAwait(true);
        if (string.IsNullOrEmpty(choice)) return;
        var dispatcher = new TerminalCommandDispatcher((text, token) => controller.SendTextAsync(text, token));
        await dispatcher.ExecuteAsync(choice, appendReturn: false, lifetime.Token).ConfigureAwait(true);
        host.CommandLibrary.Remember(choice);
    }

    private async Task ShowSettingsPanelAsync()
    {
        string[] sizes = { "12", "13", "14", "15", "16", "17", "18", "19", "20" };
        string? choice = await DisplayActionSheet(T("字号"), T("取消"), null, sizes).ConfigureAwait(true);
        if (!double.TryParse(choice, NumberStyles.Float, CultureInfo.InvariantCulture, out double size)) return;
        if (!fontScale.TrySet(size, out double applied)) return;
        await ApplyFontToAllAsync(applied).ConfigureAwait(true);
        RefreshFontBadge(applied);
    }

    // ── 应用内长按 → 终端菜单（800ms，松开取消）──────────────────────────
    private void OnTerminalPointerPressed(object? sender, PointerEventArgs e)
    {
        longPress?.Stop();
        longPress = Dispatcher.CreateTimer();
        longPress.Interval = TimeSpan.FromMilliseconds(800);
        longPress.Tick += async (_, _) =>
        {
            longPress?.Stop();
            longPress = null;
            HapticFeedback.Default.Perform(HapticFeedbackType.LongPress);
            // 应用内长按拿不到同步选区 → 必须走 ShowMenuAsync（hasSelection = null），
            // 不能传 false（那会把"复制"永久禁用，违背 §2.5）。
            if (ActiveRouter is { } router) await router.ShowMenuAsync(lifetime.Token).ConfigureAwait(true);
        };
        longPress.Start();
    }

    private void OnTerminalPointerReleased(object? sender, PointerEventArgs e)
    {
        longPress?.Stop();
        longPress = null;
    }

    // ── 软键盘（§1.5）────────────────────────────────────────────────────
    private void OnKeyboardHeightChanged(double height)
    {
        SoftKeyboardPlan plan = SoftKeyboardPolicy.Resolve(new SoftKeyboardLayout(
            ViewportHeight: Root.Height,
            KeyboardHeight: height,
            ToolbarHeight: Toolbar.IsVisible ? Toolbar.Height : 0,
            SafeAreaBottom: Root.Padding.Bottom));

        Toolbar.IsVisible = !plan.ToolbarCollapsed;
        Toolbar.IsScrollable = plan.ToolbarScrollable;
        TerminalHost.HeightRequest = plan.TerminalHeight;
        if (plan.RequiresFit) _ = ActiveView?.RequestFitAsync(lifetime.Token) ?? ValueTask.CompletedTask;
    }

    // ── 快捷键栏回调（唯一写 PTY 的入口）──────────────────────────────────
    internal async Task OnToolbarKeyAsync(TerminalKeyButton button)
    {
        TerminalKeyPress press = keys.Press(button, Environment.TickCount64);
        if (press.Kind == TerminalKeyPressKind.ModifierToggled)
        {
            RefreshModifierIndicator();
            return;
        }
        HapticFeedback.Default.Perform(HapticFeedbackType.Click);
        await SendPressAsync(press).ConfigureAwait(true);
    }

    private async Task SendPressAsync(TerminalKeyPress press)
    {
        if (press.ModifierIgnored) await ShowStatusAsync(T("Ctrl/Alt 不适用于这个按键。")).ConfigureAwait(true);
        if (press.HasSequence && Controller is { } controller)
            await controller.SendKeysAsync(press.Sequence, lifetime.Token).ConfigureAwait(true);
        RefreshModifierIndicator();
    }

    /// <summary>焦点：只碰视图，不碰控制器（T5 的 Focus 是下行 <c>{type:"focus"}</c>）。</summary>
    internal void FocusTerminal()
    {
        ActiveView?.Focus();
        _ = ActiveView?.RequestFitAsync(lifetime.Token) ?? ValueTask.CompletedTask;
    }

    // ── 小工具（被上面的片段引用，必须存在否则无法编译）─────────────────
    private static string T(string key) => MobileStrings.T(key);

    private void RefreshModifierIndicator() => Toolbar.RefreshModifiers();

    private void RefreshFontBadge(double size) =>
        Toolbar.SetFontBadge(size.ToString("0.0", CultureInfo.InvariantCulture));

    private Task ShowStatusAsync(string message) =>
        MainThread.InvokeOnMainThreadAsync(() =>
        {
            statusTimer?.Stop();
            StatusText.Text = message;
            StatusBar.IsVisible = true;
            statusTimer = Dispatcher.CreateTimer();
            // 与 terminal.js:413 的 setTimeout(..., 3500) 同值。
            statusTimer.Interval = TimeSpan.FromMilliseconds(3500);
            statusTimer.Tick += (_, _) =>
            {
                statusTimer?.Stop();
                statusTimer = null;
                StatusBar.IsVisible = false;
            };
            statusTimer.Start();
        });

    internal void OnDisappearingCleanup()
    {
        ticker.Stop();
        longPress?.Stop();
        statusTimer?.Stop();
        fontScale.Cancel();
        lifetime.Cancel();
        // 退订全局门面，避免页面销毁后仍被 TerminalStatusBus/TerminalPanels 的静态事件引用。
        TerminalStatusBus.Published -= OnStatusPublished;
        TerminalPanels.CommandRequested -= OnCommandRequested;
        TerminalPanels.HistoryRequested -= OnHistoryRequested;
        TerminalPanels.SettingsRequested -= OnSettingsRequested;
    }
}
