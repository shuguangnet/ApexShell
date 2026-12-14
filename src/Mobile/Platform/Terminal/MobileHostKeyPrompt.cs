// src/Mobile/Platform/Terminal/MobileHostKeyPrompt.cs（新增）
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// <see cref="ITerminalHostKeyPrompt"/> 的 MAUI 实现：把同步等待转成一个主线程对话框调用。
/// <para>
/// 调用线程是 SSH.NET 的传输线程（<c>SshTransport.cs:114</c> 的 <c>HostKeyReceived</c>），
/// 因此这里必须 <b>同步</b> 等 UI（桌面 <c>SessionPane.ApproveFingerprint</c> 也是
/// <c>Dispatcher.InvokeAsync(...).GetAwaiter().GetResult()</c>）。
/// 唯一的安全前提：<c>ConnectAsync</c> 全链路 async/await，UI 线程在等待期间是空闲的。
/// </para>
/// </summary>
internal sealed class MobileHostKeyPrompt(Func<HostIdentity, string?, HostKeyDecision> showDialog)
    : ITerminalHostKeyPrompt
{
    public HostKeyDecision Confirm(HostIdentity identity, string? previousFingerprint, CancellationToken token)
    {
        if (token.IsCancellationRequested) return HostKeyDecision.Cancel;
        return MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (token.IsCancellationRequested) return HostKeyDecision.Cancel;
            return showDialog(identity, previousFingerprint);
        }).GetAwaiter().GetResult();
    }
}
