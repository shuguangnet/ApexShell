// src/Mobile/Pages/TerminalTabBar.xaml.cs（新增）
using ApexShell.Mobile.Platform;
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;

namespace ApexShell.Mobile.Pages;

public partial class TerminalTabBar : ContentView
{
    private const long MenuPressMs = 700;

    private TerminalTabHost? host;
    private Func<string, Task>? closeRequested;

    internal void Bind(TerminalTabHost tabHost, Func<string, Task> closeTab)
    {
        host = tabHost ?? throw new ArgumentNullException(nameof(tabHost));
        closeRequested = closeTab ?? throw new ArgumentNullException(nameof(closeTab));
        Refresh();
    }

    /// <summary>重建标签条（标签数 ≤ 6，直接 Clear + 重建，不做增量 diff）。</summary>
    internal void Refresh()
    {
        if (host is null) return;
        Items.Children.Clear();
        string? active = host.Tabs.ActiveId;
        foreach (TerminalTab tab in host.Tabs.Tabs)
            Items.Children.Add(CreateChip(tab, string.Equals(tab.Id, active, StringComparison.Ordinal)));
    }

    private View CreateChip(TerminalTab tab, bool active)
    {
        var dot = new BoxView
        {
            WidthRequest = 7, HeightRequest = 7, CornerRadius = new CornerRadius(3.5),
            Color = Color.FromArgb(TerminalTabVisuals.StateColor(tab.State)),
            VerticalOptions = LayoutOptions.Center,
        };
        var title = new Label
        {
            Text = tab.Title, FontSize = 12,
            TextColor = Color.FromArgb(active ? "#FFFFFF" : "#AAB6C7"),
            VerticalTextAlignment = TextAlignment.Center,
        };
        var chip = new Border
        {
            Content = new HorizontalStackLayout { Spacing = 6, Children = { dot, title } },
            Padding = new Thickness(10, 6), Margin = new Thickness(0, 0, 6, 0),
            StrokeThickness = 0, StrokeShape = new RoundRectangle { CornerRadius = 6 },
            BackgroundColor = Color.FromArgb(active ? "#1D54C3" : "#141A23"),
        };
        // 无障碍：状态写进描述（§5.5 的 M-T6-A1）。
        SemanticProperties.SetDescription(chip, tab.Title + "，" + TerminalTabVisuals.StateLabel(tab.State));

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => { if (host is not null) _ = host.ActivateAsync(tab.Id, CancellationToken.None); };
        chip.GestureRecognizers.Add(tap);

        // 长按 → 重命名 / 断开 / 关闭。先 Stop 旧定时器，避免叠加。
        var pointer = new PointerGestureRecognizer();
        IDispatcherTimer? press = null;
        pointer.PointerPressed += (_, _) =>
        {
            press?.Stop();
            press = null;
            IDispatcherTimer timer = Dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(MenuPressMs);
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                press = null;
                await ShowTabMenuAsync(tab).ConfigureAwait(true);
            };
            timer.Start();
            press = timer;
        };
        pointer.PointerReleased += (_, _) => { press?.Stop(); press = null; };
        pointer.PointerExited += (_, _) => { press?.Stop(); press = null; };
        chip.GestureRecognizers.Add(pointer);
        return chip;
    }

    private async Task ShowTabMenuAsync(TerminalTab tab)
    {
        if (host is null) return;
        Page? page = Application.Current?.Windows.FirstOrDefault()?.Page;
        if (page is null) return;

        string rename = MobileStrings.T("重命名…");
        string disconnect = MobileStrings.T("断开连接");
        string close = MobileStrings.T("关闭");
        bool busy = TerminalTabVisuals.IsBusy(tab.State);
        string[] buttons = busy ? new[] { rename, disconnect, close } : new[] { rename, close };
        string? choice = await page.DisplayActionSheet(
            tab.Title, MobileStrings.T("取消"), null, buttons).ConfigureAwait(true);

        if (string.Equals(choice, rename, StringComparison.Ordinal))
        {
            string? value = await page.DisplayPromptAsync(
                MobileStrings.T("重命名标签"), tab.Title, MobileStrings.T("保存"), MobileStrings.T("取消"),
                tab.DefaultTitle, TerminalTabController.MaxTitleLength, Keyboard.Text, tab.Title).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(value)) host.Tabs.Rename(tab.Id, value);
        }
        else if (string.Equals(choice, disconnect, StringComparison.Ordinal))
        {
            await host.DisconnectAsync(tab.Id).ConfigureAwait(true);
        }
        else if (string.Equals(choice, close, StringComparison.Ordinal) && closeRequested is not null)
        {
            await closeRequested(tab.Id).ConfigureAwait(true);
        }
    }
}
