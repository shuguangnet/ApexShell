// src/MobileSecurity/Terminal/TerminalChannelFactory.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 一次终端连接请求。凭据由调用方（T6 的登录页）解析后传入：
/// <list type="bullet">
/// <item>密码认证：<see cref="Secret"/> 是密码；</item>
/// <item>密钥库私钥（<c>ManagedKeyId</c> 非空）：<see cref="Secret"/> 传空串，
///       Core 会用 <c>SshKeyLibrary.Open</c> 取私钥（桌面同口径，<c>SessionPane.xaml.cs:160</c>）；</item>
/// <item>桌面文件私钥（<c>KeyPath</c> 非空且 <c>ManagedKeyId</c> 为空）：<see cref="ConnectionCapabilities"/>
///       已在连接前判为 DesktopOnly。</item>
/// </list>
/// <para>
/// <see cref="Workspace"/> 只用于解析跳板机（<c>RouteKind.Jump</c>）；直连可以传 null。
/// </para>
/// </summary>
public sealed record TerminalConnectionRequest(
    ServerProfile Server,
    string Secret,
    bool RememberSecret = false,
    Workspace? Workspace = null);

/// <summary>
/// 会话打开器。<see cref="SshTerminalChannelFactory"/> 是生产实现；
/// 测试用 fake 抛异常/返回 <see cref="ITerminalChannel"/> 的替身。
/// </summary>
public interface ITerminalChannelFactory
{
    Task<ITerminalChannel> OpenAsync(
        TerminalConnectionRequest request,
        TerminalSize size,
        Func<HostIdentity, string?, HostKeyDecision> approve,
        CancellationToken token);
}

/// <summary>
/// 生产实现：先解析路由（跳板机/代理密码），再打开终端，最后把路由的所有权交给
/// <see cref="TerminalSessionChannel"/>（释放时一起 Dispose，避免隧道/跳板机泄漏）。
/// </summary>
public sealed class SshTerminalChannelFactory(
    SshTransport transport,
    ITerminalRouteResolver? resolver = null) : ITerminalChannelFactory
{
    public async Task<ITerminalChannel> OpenAsync(
        TerminalConnectionRequest request,
        TerminalSize size,
        Func<HostIdentity, string?, HostKeyDecision> approve,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approve);

        SshRoute? route = null;
        try
        {
            if (resolver is not null)
                route = await resolver.ResolveAsync(request, approve, token).ConfigureAwait(false);

            // 注意：这里刻意 .ConfigureAwait(false)。SshTransport 的 HostKeyReceived 回调会在
            // SSH.NET 传输线程上同步等待 approve（可能等 UI），Controller 侧必须保持"不在 UI 线程上同步阻塞"。
            TerminalSession session = await transport
                .OpenTerminalAsync(request.Server, request.Secret, approve, size, token, route: route)
                .ConfigureAwait(false);
            return new TerminalSessionChannel(session, route);
        }
        catch
        {
            // 打开失败：route（跳板机 client / 代理密码对象）必须在这里释放，
            // 否则跳板机连接会一直挂到进程退出。
            route?.Dispose();
            throw;
        }
    }
}
