// src/Mobile/Platform/Terminal/TerminalPanels.cs（新增，极薄门面）
namespace ApexShell.Mobile.Platform;

/// <summary>
/// 命令/历史/设置面板的打开信号。面板本体属于 T6 的 UI 骨架（三个 <see cref="Microsoft.Maui.Controls.ContentPage"/>），
/// 但它们的**数据**（历史、快捷命令、字号）分别来自 <c>ITerminalCommandLibrary</c> 与
/// <c>TerminalFontScalePolicy</c>，因此打开动作只需要一个事件，保证 <c>MauiTerminalUiHost</c> 可复用。
/// </summary>
internal static class TerminalPanels
{
    internal static event Action? CommandRequested;
    internal static event Action? HistoryRequested;
    internal static event Action? SettingsRequested;

    internal static void ShowCommand() => CommandRequested?.Invoke();
    internal static void ShowHistory() => HistoryRequested?.Invoke();
    internal static void ShowSettings() => SettingsRequested?.Invoke();
}
