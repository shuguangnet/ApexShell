// src/Mobile/Platform/Terminal/OffThreadPromptAdapter.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 把"同步阻塞的对话框调用"强制切到线程池线程。
/// <para>
/// 为什么需要：<see cref="TerminalSessionController.ConnectAsync"/> 的同步段（`MobileAvailability.Check`）
/// 可能在 UI 线程上执行；若某天有人在 UI 线程上直接调用 <see cref="ITerminalProxyPasswordPrompt.Ask"/>，
/// 对话框实现的 <c>MainThread.IsMainThread</c> 守卫会抛异常（安全但打断连接）。本适配器把它变成
/// "切到线程池再阻塞"，让 UI 线程永远不被同步等待。
/// </para>
/// </summary>
internal sealed class OffThreadProxyPrompt(ITerminalProxyPasswordPrompt inner) : ITerminalProxyPasswordPrompt
{
    public string? Ask(ServerProfile server, RouteSettings route, CancellationToken token) =>
        Task.Run(() => inner.Ask(server, route, token), token).GetAwaiter().GetResult();
}

/// <summary>指纹确认的同一适配器（防御性；生产路径下调用线程本来就是 SSH.NET 传输线程）。</summary>
internal sealed class OffThreadHostKeyPrompt(ITerminalHostKeyPrompt inner) : ITerminalHostKeyPrompt
{
    public HostKeyDecision Confirm(HostIdentity identity, string? previousFingerprint, CancellationToken token) =>
        Task.Run(() => inner.Confirm(identity, previousFingerprint, token), token).GetAwaiter().GetResult();
}
