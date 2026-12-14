// src/Mobile/Platform/Terminal/MauiProxyPasswordPrompt.cs（新增）
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// <see cref="ITerminalProxyPasswordPrompt"/> 的 MAUI 实现。
/// 与桌面 <c>Dialogs.Network.cs:251-260</c> 同义：标题"代理认证"、字段"{user}@{host} 的代理密码"。
/// 返回 null = 用户取消（T5 的 <c>SshRouteResolver</c> 会把它当"取消连接"）。
/// </summary>
internal sealed class MauiProxyPasswordPrompt : ITerminalProxyPasswordPrompt
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public string? Ask(ServerProfile server, RouteSettings route, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(route);
        if (token.IsCancellationRequested) return null;
        if (MainThread.IsMainThread)
            throw new InvalidOperationException("代理密码输入不能在 UI 线程上同步等待（MAUI 没有嵌套消息泵）。");

        Task<string?> dialog = ShowAsync(route, token);
        try
        {
            return dialog.WaitAsync(Timeout, token).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    private static Task<string?> ShowAsync(RouteSettings route, CancellationToken token)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            Page? page = Application.Current?.Windows.FirstOrDefault()?.Page;
            if (page is null)
            {
                completion.TrySetResult(null);
                return;
            }
            string title = "代理认证";
            string label = string.IsNullOrEmpty(route.User)
                ? $"{route.Host} 的代理密码"
                : $"{route.User}@{route.Host} 的代理密码";
            // DisplayPromptAsync 的返回值：null = 取消，"" = 空密码（视为取消，避免把空串当密码重试）。
            string? value = await page.DisplayPromptAsync(title, label, "继续", "取消", "代理密码", 256,
                Keyboard.Password, string.Empty).ConfigureAwait(true);
            completion.TrySetResult(string.IsNullOrEmpty(value) ? null : value);
        });
        return completion.Task;
    }
}
