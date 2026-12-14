// src/MobileSecurity/Terminal/ITerminalRouteResolver.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 代理密码的 UI 接缝（T6 实现）。返回 null/空串视为"用户取消"。
/// 桌面等价入口是 <c>Dialogs.AskProxyPassword</c>（<c>SessionPane.xaml.cs:129</c>）。
/// </summary>
public interface ITerminalProxyPasswordPrompt
{
    string? Ask(ServerProfile server, RouteSettings route, CancellationToken token);
}

/// <summary>
/// 跳板机打开器。抽成接口只为可测：生产实现直接转发
/// <c>SshTransport.OpenJumpAsync</c>（<c>SshTransport.cs:60-83</c>）。
/// </summary>
public interface ITerminalJumpOpener
{
    Task<SshRoute> OpenAsync(
        ServerProfile destination,
        ServerProfile jump,
        string secret,
        Func<HostIdentity, string?, HostKeyDecision> approve,
        CancellationToken token);
}

/// <summary>
/// 连接前的路由准备。返回的 <see cref="SshRoute"/> 由调用方
/// （<see cref="SshTerminalChannelFactory"/> → <see cref="TerminalSessionChannel"/>）负责释放。
/// </summary>
public interface ITerminalRouteResolver
{
    Task<SshRoute?> ResolveAsync(
        TerminalConnectionRequest request,
        Func<HostIdentity, string?, HostKeyDecision> approve,
        CancellationToken token);
}

/// <summary>生产实现：转发到 <see cref="SshTransport.OpenJumpAsync"/>。</summary>
public sealed class SshTransportJumpOpener(SshTransport transport) : ITerminalJumpOpener
{
    public Task<SshRoute> OpenAsync(ServerProfile destination, ServerProfile jump, string secret,
        Func<HostIdentity, string?, HostKeyDecision> approve, CancellationToken token) =>
        transport.OpenJumpAsync(destination, jump, secret, approve, token);
}

/// <summary>
/// 路由解析器：把桌面的 <c>SessionPane.PrepareRouteAsync</c>（`SessionPane.xaml.cs:110-160`）
/// 中**与 UI 无关**的部分搬过来，零 Core 改动。
/// <list type="bullet">
/// <item><c>Jump</c>：从 <see cref="Workspace"/> 找跳板机、解析凭据、调
///       <see cref="ITerminalJumpOpener"/> 拿 <see cref="SshRoute"/>；</item>
/// <item><c>Http/Socks4/Socks5</c> 且 <c>Route.User</c> 非空：向 T6 要密码，
///       构造 <c>new SshRoute(password)</c>（`SshTransport.cs:171-173` 需要它）；</item>
/// <item><c>Direct</c> / <c>TcpRelay</c>：返回 null；</item>
/// <item><c>Vless</c>：抛异常（纵深防御，正常已被 <see cref="ConnectionCapabilities"/> 拦截）。</item>
/// </list>
/// </summary>
public sealed class SshRouteResolver(
    ITerminalJumpOpener jumps,
    ISshCredentials credentials,
    ITerminalProxyPasswordPrompt? proxyPrompt = null) : ITerminalRouteResolver
{
    public async Task<SshRoute?> ResolveAsync(
        TerminalConnectionRequest request,
        Func<HostIdentity, string?, HostKeyDecision> approve,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approve);
        token.ThrowIfCancellationRequested();

        if (request.Server.Route is not { } route) return null;
        switch (route.Kind)
        {
            case RouteKind.Direct:
            case RouteKind.TcpRelay:
                return null;

            case RouteKind.Vless:
                // ConnectionCapabilities.Check 已把 VLESS 判为 DesktopOnly；
                // 这里只防止调用方绕过能力判定。
                throw new IOException("该连接使用 VLESS 节点，移动端暂不支持连接。");

            case RouteKind.Jump:
            {
                Workspace workspace = request.Workspace
                    ?? throw new IOException("缺少工作区，无法解析跳板机。");
                ServerProfile jump = workspace.Servers.FirstOrDefault(item => item.Id == route.JumpId)
                    ?? throw new IOException("跳板机已移除，请编辑此连接的网络设置。");
                if (!ConnectionCapabilities.Check(jump, workspace).CanConnect)
                    throw new IOException("跳板机在移动端不可用，请先在桌面版调整网络路径。");
                string secret = ResolveSecret(jump);
                // destination 是目标机（主机密钥校验绑定它），jump 是跳板机。
                return await jumps.OpenAsync(request.Server, jump, secret, approve, token).ConfigureAwait(false);
            }

            case RouteKind.Http:
            case RouteKind.Socks4:
            case RouteKind.Socks5:
            {
                if (route.User.Length == 0) return null;   // 匿名代理：密码用空串
                string? password = proxyPrompt?.Ask(request.Server, route, token);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(password))
                    throw new IOException("代理需要密码，本次连接已取消。");
                return new SshRoute(password);
            }

            default:
                return null;
        }
    }

    /// <summary>跳板机凭据。与桌面 <c>SessionPane.GetLogin</c> 同口径：
    /// 密钥库私钥（<c>ManagedKeyId</c>）不需要 secret，Core 会用 <c>SshKeyLibrary.Open</c>。</summary>
    private string ResolveSecret(ServerProfile server)
    {
        if (server.Authentication == AuthenticationKind.PrivateKey && server.ManagedKeyId.HasValue) return "";
        string? secret = credentials.Read(server);
        if (secret is null && server.Authentication == AuthenticationKind.Password)
            throw new IOException("跳板机缺少登录凭据，请先在连接设置中保存密码。");
        return secret ?? "";
    }
}
