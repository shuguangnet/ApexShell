using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel.DataTransfer;

namespace ApexShell.Mobile.Platform;

/// <summary>系统剪贴板适配（T11 裁定 C-04，零外部包）。</summary>
internal sealed class MauiClipboard : ITerminalClipboard
{
    public async ValueTask<string?> ReadTextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? text = await MainThread.InvokeOnMainThreadAsync(
            () => Clipboard.Default.GetTextAsync()).ConfigureAwait(false);
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public async ValueTask WriteTextAsync(string text, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(text);
        token.ThrowIfCancellationRequested();
        await MainThread.InvokeOnMainThreadAsync(
            () => Clipboard.Default.SetTextAsync(text)).ConfigureAwait(false);
    }
}
