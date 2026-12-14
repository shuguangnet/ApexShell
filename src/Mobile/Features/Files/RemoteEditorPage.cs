using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Files;

/// <summary>
/// 远端文本文件的轻量编辑器（4 MiB 以内、编码与换行风格由 Core 保留）。
/// <para>
/// **用模态页而不是 <c>DisplayPromptAsync</c>**：多行文本 + 光标/选择在 <c>Editor</c> 里才可用。
/// 页面由调用方 <c>new</c> 出来再 <c>PushModalAsync</c>（**没有**无参构造、**不**注册路由，
/// 因此绝不能用 <c>Shell.GoToAsync</c> —— 那会抛 <c>MissingMethodException</c>）。
/// </para>
/// <para>
/// 保存委托返回**新的** <see cref="RemoteDocument"/>（<c>RemoteFiles.Editing.cs:95</c> 会给出新
/// SHA-256 与新文本）。本页保存成功后把它记到 <see cref="document"/>，否则第二次保存仍带打开时的
/// 旧 SHA-256，必然被 Core 判为"文件已被他人修改"（`RemoteFiles.Editing.cs:90-92`），
/// 且关闭时还会用最初的文本误报"放弃修改？"。
/// </para>
/// <para>
/// 保存冲突时**不关闭页面、不清空 Editor**：让用户复制内容后重新打开合并
/// （与桌面 <c>RemoteEditorWindow</c> 同口径）。
/// </para>
/// </summary>
public sealed class RemoteEditorPage : ContentPage
{
    private readonly Func<RemoteDocument, string, CancellationToken, Task<RemoteDocument>> save;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Editor editor;
    private readonly Label status;
    private RemoteDocument document;

    public RemoteEditorPage(
        RemoteDocument document,
        Func<RemoteDocument, string, CancellationToken, Task<RemoteDocument>> save)
    {
        this.document = document ?? throw new ArgumentNullException(nameof(document));
        this.save = save ?? throw new ArgumentNullException(nameof(save));

        Title = document.Path;
        editor = new Editor
        {
            Text = document.Text,
            AutoSize = EditorAutoSizeOption.Disabled,
            FontFamily = "DejaVu Sans Mono",
            FontSize = 13,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
        };
        status = new Label { FontSize = 11, TextColor = Colors.Gray, Text = document.Format };

        var saveButton = new Button { Text = "保存" };
        saveButton.Clicked += async (_, _) => await SaveAsync().ConfigureAwait(true);
        var closeButton = new Button { Text = "关闭" };
        closeButton.Clicked += async (_, _) => await CloseAsync().ConfigureAwait(true);

        var toolbar = new HorizontalStackLayout { Spacing = 8, Children = { saveButton, closeButton, status } };
        var hint = new Label
        {
            Text = "4 MiB 以内的普通文本文件；保存时若服务器内容已变将拒绝覆盖。",
            FontSize = 11,
            TextColor = Colors.Gray,
        };

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
            },
        };
        grid.Add(toolbar, 0, 0);
        grid.Add(editor, 0, 1);
        grid.Add(hint, 0, 2);
        Content = grid;

        Disappearing += (_, _) => lifetime.Cancel();
    }

    private async Task SaveAsync()
    {
        try
        {
            // 传入**当前**文档（含上一次保存后的新 SHA-256）。
            RemoteDocument saved = await save(document, editor.Text ?? string.Empty, lifetime.Token)
                .ConfigureAwait(true);
            document = saved;
            status.Text = "已保存";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 保留编辑内容（绝不清空 Editor），把 Core 的原因原样给出。
            status.Text = error.Message;
        }
    }

    private async Task CloseAsync()
    {
        if (!string.Equals(editor.Text ?? string.Empty, document.Text, StringComparison.Ordinal))
        {
            bool discard = await DisplayAlert("放弃修改？", "有未保存的内容。", "放弃", "继续编辑").ConfigureAwait(true);
            if (!discard) return;
        }
        await Navigation.PopModalAsync().ConfigureAwait(true);
    }
}
