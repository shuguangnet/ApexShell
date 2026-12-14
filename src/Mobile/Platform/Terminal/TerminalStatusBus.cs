// src/Mobile/Platform/Terminal/TerminalStatusBus.cs（新增，极薄门面）
namespace ApexShell.Mobile.Platform;

/// <summary>
/// 状态条广播。存在的唯一理由：<c>MauiTerminalUiHost</c> 是<strong>无状态</strong>的服务
/// （它在标签/页面切换后仍是同一个实例），它不能直接持有 <c>TerminalPage</c> 的控件；
/// 页面订阅本事件把消息写到 <c>StatusBar</c>。
/// </summary>
internal static class TerminalStatusBus
{
    internal static event Action<string>? Published;

    internal static void Publish(string message)
    {
        if (!string.IsNullOrEmpty(message)) Published?.Invoke(message);
    }
}
