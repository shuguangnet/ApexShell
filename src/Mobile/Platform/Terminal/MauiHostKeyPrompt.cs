// src/Mobile/Platform/Terminal/MauiHostKeyPrompt.cs（新增；取代 T5 §2.9 的 MobileHostKeyPrompt）
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// <see cref="ITerminalHostKeyPrompt"/> 的 MAUI 实现。
/// <para>
/// **线程契约（与 T5 §2.9 不同，这是有意的纠正）**：
/// <list type="bullet">
/// <item>UI 线程**只负责显示**：<see cref="ShowAsync"/> 用 <see cref="MainThread.BeginInvokeOnMainThread(Action)"/>
///       排一个模态页，然后立即返回 <see cref="Task{TResult}"/>；</item>
/// <item>阻塞发生在**调用线程**（SSH.NET 的传输线程）：<c>WaitAsync</c> 带 60s 超时与取消；</item>
/// <item>若调用方在 UI 线程上调 <see cref="Confirm"/>，立刻抛 <see cref="InvalidOperationException"/>
///       而不是挂死 —— 把潜在死锁变成可诊断的错误（T5 的 <c>HostKeyChecks</c> 不编译本文件，零影响）。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class MauiHostKeyPrompt : ITerminalHostKeyPrompt
{
    /// <summary>用户确认指纹的最长等待（超过按 Cancel 处理，连接被安全中止）。</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public HostKeyDecision Confirm(HostIdentity identity, string? previousFingerprint, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (token.IsCancellationRequested) return HostKeyDecision.Cancel;
        if (MainThread.IsMainThread)
            throw new InvalidOperationException(
                "主机指纹确认不能在 UI 线程上同步等待（MAUI 没有嵌套消息泵，会死锁）。");

        Task<HostKeyDecision> dialog = ShowAsync(identity, previousFingerprint, token);
        try
        {
            return dialog.WaitAsync(Timeout, token).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            return HostKeyDecision.Cancel;
        }
        catch (OperationCanceledException)
        {
            return HostKeyDecision.Cancel;
        }
    }

    private static Task<HostKeyDecision> ShowAsync(HostIdentity identity, string? previous, CancellationToken token)
    {
        var completion = new TaskCompletionSource<HostKeyDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            Page? page = Application.Current?.Windows.FirstOrDefault()?.Page;
            if (page is null)
            {
                completion.TrySetResult(HostKeyDecision.Cancel);
                return;
            }
            var dialog = new HostKeyDialogPage(identity, previous);
            using CancellationTokenRegistration registration = token.Register(() =>
            {
                completion.TrySetResult(HostKeyDecision.Cancel);
                _ = dialog.CloseAsync();
            });
            await page.Navigation.PushModalAsync(dialog, animated: true).ConfigureAwait(true);
            HostKeyDecision decision = await dialog.Result.ConfigureAwait(true);
            completion.TrySetResult(decision);
        });
        return completion.Task;
    }
}
