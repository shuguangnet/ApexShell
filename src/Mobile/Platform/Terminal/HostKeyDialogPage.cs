// src/Mobile/Platform/Terminal/HostKeyDialogPage.cs（新增，一个页面 100 行内）
using Microsoft.Maui.Controls;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 三态指纹对话框。与桌面 <c>Dialogs.HostKey.cs</c> 同义：
/// 展示 <c>Endpoint</c> / <c>Algorithm</c> / <c>Fingerprint</c>；有旧指纹时提供"查看原指纹"；
/// 三个按钮：只接受本次 / 接受并保存 / 取消（默认焦点）。
/// </summary>
internal sealed class HostKeyDialogPage : ContentPage
{
    private readonly TaskCompletionSource<HostKeyDecision> result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HostKeyDialogPage(HostIdentity identity, string? previous)
    {
        Title = "安全警告";
        BackgroundColor = Color.FromArgb("#F2F2F2");

        var layout = new VerticalStackLayout { Padding = new Thickness(18, 16), Spacing = 10 };
        layout.Add(new Label
        {
            Text = previous is null
                ? $"首次连接主机 {identity.Endpoint}，请先核对主机密钥指纹。如果无法确认，请取消连接。"
                : $"主机 {identity.Endpoint} 的密钥已经改变，连接可能被劫持。如果无法确认，请取消连接。",
            TextColor = Colors.Black,
        });
        layout.Add(new Label { Text = "是否接受该密钥？", TextColor = Colors.Black });
        layout.Add(new Label { Text = $"主机密钥指纹:  {identity.Algorithm}", TextColor = Colors.Black });
        layout.Add(new Label
        {
            Text = identity.Fingerprint,
            FontFamily = "monospace",
            TextColor = Colors.Black,
            LineBreakMode = LineBreakMode.CharacterWrap,
        });

        if (previous is not null)
        {
            var old = new Label
            {
                Text = "原主机密钥指纹:  " + previous,
                FontFamily = "monospace",
                TextColor = Colors.DimGray,
                IsVisible = false,
                LineBreakMode = LineBreakMode.CharacterWrap,
            };
            layout.Add(old);
            var toggle = new Button { Text = "查看原指纹", FontSize = 12, HeightRequest = 32 };
            toggle.Clicked += (_, _) =>
            {
                old.IsVisible = !old.IsVisible;
                toggle.Text = old.IsVisible ? "收起原指纹" : "查看原指纹";
            };
            layout.Add(toggle);
        }

        var actions = new HorizontalStackLayout { Spacing = 8, HorizontalOptions = LayoutOptions.End, Margin = new Thickness(0, 12, 0, 0) };
        actions.Add(MakeButton("只接受本次", HostKeyDecision.Once, primary: false));
        actions.Add(MakeButton("接受并保存", HostKeyDecision.Save, primary: true));
        actions.Add(MakeButton("取消", HostKeyDecision.Cancel, primary: false));
        layout.Add(actions);
        Content = new ScrollView { Content = layout };

        Button MakeButton(string text, HostKeyDecision decision, bool primary)
        {
            var button = new Button
            {
                Text = text,
                FontSize = 13,
                HeightRequest = 40,
                BackgroundColor = primary ? Color.FromArgb("#215FE1") : Color.FromArgb("#EAF3FB"),
                TextColor = primary ? Colors.White : Colors.Black,
            };
            button.Clicked += async (_, _) =>
            {
                result.TrySetResult(decision);
                await CloseAsync().ConfigureAwait(true);
            };
            return button;
        }
    }

    internal Task<HostKeyDecision> Result => result.Task;

    internal async Task CloseAsync()
    {
        result.TrySetResult(HostKeyDecision.Cancel);
        if (Navigation.ModalStack.Count > 0) await Navigation.PopModalAsync(animated: true).ConfigureAwait(true);
    }

    /// <summary>物理返回键 / 手势返回会直接 pop 模态页：这里兜底成 Cancel（不信任）。</summary>
    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        result.TrySetResult(HostKeyDecision.Cancel);
    }
}
