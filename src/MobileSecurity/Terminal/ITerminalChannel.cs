// src/MobileSecurity/Terminal/ITerminalChannel.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 一条已建立的终端通道。成员与 <see cref="TerminalSession"/> 的 public API 一一对应
/// （<c>SshTransport.cs:399-448</c>），不新增语义。
/// <para>
/// 存在的唯一理由：<see cref="TerminalSession"/> 是 <c>sealed</c> 且构造函数 <c>internal</c>，
/// 单元测试无法实例化它。控制器依赖本接口后，连接失败/断开/输入路由都可测。
/// </para>
/// </summary>
public interface ITerminalChannel : IDisposable
{
    /// <summary><c>TerminalSession.TrySend</c>：队列满/传输中/已断开时返回 false。</summary>
    bool TrySend(string text);

    /// <summary><c>TerminalSession.SendControlAsync</c>：只允许 Ctrl+C / Ctrl+D。</summary>
    Task SendControlAsync(char control);

    /// <summary><c>TerminalSession.Resize</c>：进单写者队列，按序应用到 PTY。</summary>
    void Resize(TerminalSize size);

    /// <summary><c>TerminalSession.ReadAsync</c> 的 public 两参重载（无 ZMODEM）。</summary>
    Task ReadAsync(Func<ReadOnlyMemory<byte>, Task> output, CancellationToken token);
}

/// <summary>
/// 通道释放顺序（会话 + 路由）。抽成 **public** 静态方法只为让"路由一定被释放"可被单测
/// （<see cref="TerminalSession"/> 无法 fake，但 <see cref="IDisposable"/> 可以）；
/// 业务代码只应通过 <see cref="ITerminalChannel.Dispose"/> 间接调用它。
/// <para>
/// 顺序：先 <c>session.Dispose()</c>（关闭目标机 SSH 通道），再 <c>route.Dispose()</c>
/// （关闭跳板机 client 或本地代理）。两者是独立的 <c>BaseClient</c>，顺序不影响正确性，
/// 但先关会话可以避免目标连接在跳板机被拆掉后产生一次无意义的重连日志。
/// </para>
/// </summary>
public static class TerminalChannelDisposal
{
    internal static void Release(IDisposable? session, IDisposable? route)
    {
        try { session?.Dispose(); }
        finally { route?.Dispose(); }
    }
}

/// <summary>真实适配器。逐行转发，不做任何额外缓冲；Dispose 时必须同时释放路由。</summary>
internal sealed class TerminalSessionChannel(TerminalSession session, IDisposable? route = null)
    : ITerminalChannel, ITerminalSftpAnchor
{
    public TerminalSession Session => session;
    public SshRoute? Route => route as SshRoute;

    public bool TrySend(string text) => session.TrySend(text);
    public Task SendControlAsync(char control) => session.SendControlAsync(control);
    public void Resize(TerminalSize size) => session.Resize(size);
    public Task ReadAsync(Func<ReadOnlyMemory<byte>, Task> output, CancellationToken token) =>
        session.ReadAsync(output, token);
    public void Dispose() => TerminalChannelDisposal.Release(session, route);
}
