// src/MobileSecurity/Terminal/ITerminalViewFactory.cs（新增：非 UI 契约；MAUI 层实现）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 创建一个新的终端视图（新 <c>HybridWebView</c> 或复用一个池化容器）。
/// 实现方必须返回 <see cref="ITerminalView.Generation"/> 递增的新实例。
/// </summary>
public interface ITerminalViewFactory
{
    Task<ITerminalView> CreateAsync(string tabId, CancellationToken token);
}
