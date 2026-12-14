// src/Mobile/Platform/Terminal/MauiTerminalUiHost.cs（新增，节选：菜单/状态/查找/草稿）
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace ApexShell.Mobile.Platform;

internal sealed class MauiTerminalUiHost(Page page, Func<Page?> activePage) : ITerminalUiHost
{
    private CancellationTokenSource? statusLifetime;

    public Task<string?> AskTextAsync(string title, string? seed, CancellationToken token) =>
        MainThread.InvokeOnMainThreadAsync(() => page.DisplayPromptAsync(
            title, "查找内容", "查找", "取消", "查找内容", 256, Keyboard.Text, seed ?? string.Empty));

    public Task<TerminalDraftResult> ShowDraftAsync(string? seed, CancellationToken token) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            Page? host = activePage() ?? page;
            var editor = new Editor
            {
                Text = seed ?? string.Empty,
                HeightRequest = 180,
                Placeholder = "草稿（粘贴不执行；勾选后才会回车）",
                Keyboard = Keyboard.Create(KeyboardFlags.None),
            };
            var append = new CheckBox { IsChecked = false };
            var layout = new VerticalStackLayout { Padding = new Thickness(16), Spacing = 8 };
            layout.Add(new Label { Text = "草稿粘贴", FontSize = 15 });
            layout.Add(editor);
            layout.Add(new HorizontalStackLayout
            {
                Spacing = 6,
                Children = { append, new Label { Text = "粘贴并执行（追加回车）", VerticalTextAlignment = TextAlignment.Center } },
            });
            var confirm = new TaskCompletionSource<TerminalDraftResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var paste = new Button { Text = "粘贴" };
            var execute = new Button { Text = "粘贴并执行" };
            var cancel = new Button { Text = "取消" };
            paste.Clicked += (_, _) => confirm.TrySetResult(new TerminalDraftResult(true, editor.Text ?? "", append.IsChecked));
            execute.Clicked += (_, _) => confirm.TrySetResult(new TerminalDraftResult(true, editor.Text ?? "", true));
            cancel.Clicked += (_, _) => confirm.TrySetResult(new TerminalDraftResult(false, "", false));
            layout.Add(new HorizontalStackLayout { Spacing = 8, Children = { cancel, paste, execute } });

            var dialog = new ContentPage { Title = "草稿粘贴", Content = new ScrollView { Content = layout } };
            // 兜底 ①：系统返回键/侧滑手势会直接 pop 模态页，此时 confirm 永远不会被按钮置位
            // → 必须用 Disappearing 把它置成"取消"，否则 DraftAsync 永久挂起（评审阻断项 2）。
            dialog.Disappearing += (_, _) => confirm.TrySetResult(new TerminalDraftResult(false, "", false));
            // 兜底 ②：页面关闭/会话取消时同样置为取消（token 由调用方传入）。
            using CancellationTokenRegistration registration = token.Register(
                () => confirm.TrySetResult(new TerminalDraftResult(false, "", false)));
            await host.Navigation.PushModalAsync(dialog, animated: true).ConfigureAwait(true);
            try
            {
                return await confirm.Task.ConfigureAwait(true);
            }
            finally
            {
                if (host.Navigation.ModalStack.Count > 0)
                    await host.Navigation.PopModalAsync(animated: true).ConfigureAwait(true);
            }
        });

    public Task<TerminalMenuAction?> ShowMenuAsync(IReadOnlyList<TerminalMenuItem> items, CancellationToken token) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(items);
            Page? host = activePage() ?? page;
            // 只允许**一项**进入 destruction 槽；其余项（包括另一个"危险"动作 Ctrl+D）必须留在 buttons 里，
            // 否则会被静默丢弃（评审阻断项 3：模型里曾把 Interrupt 与 EndOfFile 同时标 Destructive）。
            TerminalMenuItem? destructive = TerminalMenuModel.DestructiveItem(items);
            string[] buttons = items
                .Where(item => item.Enabled && !ReferenceEquals(item, destructive))
                .Select(item => item.Label)
                .ToArray();
            string? choice = await host.DisplayActionSheet(
                "终端", "取消", destructive?.Label, buttons).ConfigureAwait(true);
            if (string.IsNullOrEmpty(choice) || choice == "取消") return (TerminalMenuAction?)null;
            TerminalMenuItem? picked = items.FirstOrDefault(item =>
                item.Enabled && (item.Label == choice || (item.Destructive && item.Label == choice)));
            return picked?.Action;
        });

    public Task ShowStatusAsync(string message, CancellationToken token) =>
        MainThread.InvokeOnMainThreadAsync(() =>
        {
            statusLifetime?.Cancel();
            statusLifetime = new CancellationTokenSource();
            // 3.5 秒自动消失（与 terminal.js:413 的 setTimeout(..., 3500) 同值）。
            _ = Task.Delay(3500, statusLifetime.Token).ContinueWith(_ => { }, TaskScheduler.Default);
            TerminalStatusBus.Publish(message);
        });

    public Task ShowCommandPanelAsync(CancellationToken token) => MainThread.InvokeOnMainThreadAsync(() => TerminalPanels.ShowCommand());
    public Task ShowHistoryPanelAsync(CancellationToken token) => MainThread.InvokeOnMainThreadAsync(() => TerminalPanels.ShowHistory());
    public Task ShowSettingsAsync(CancellationToken token) => MainThread.InvokeOnMainThreadAsync(() => TerminalPanels.ShowSettings());

    public Task<bool> ConfirmAsync(string message, CancellationToken token) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            Page? host = activePage() ?? page;
            return await host.DisplayAlert("终端", message, "确定", "取消").ConfigureAwait(true);
        });
}
