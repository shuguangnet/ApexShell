// src/MobileSecurity/Interaction/ITerminalClipboard.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>剪贴板抽象。MAUI 实现用 <c>Microsoft.Maui.ApplicationModel.DataTransfer.Clipboard.Default</c>。</summary>
public interface ITerminalClipboard
{
    /// <summary>读文本；无文本/被系统拒绝时返回 null（不得抛）。</summary>
    Task<string?> ReadTextAsync(CancellationToken token);

    /// <summary>写文本。空串必须被调用方提前拦截（这里不校验）。</summary>
    Task WriteTextAsync(string text, CancellationToken token);
}
