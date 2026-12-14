// tests/MobileTerminal/RouteChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class RouteChecks
{
    internal static async Task RunAsync()
    {
        await DirectAndRelayReturnNullAsync().ConfigureAwait(false);
        await JumpResolvesRouteAndSecretAsync().ConfigureAwait(false);
        await JumpManagedKeyUsesEmptySecretAsync().ConfigureAwait(false);
        await JumpMissingWorkspaceThrowsAsync().ConfigureAwait(false);
        await JumpDesktopOnlyThrowsAsync().ConfigureAwait(false);
        await ProxyPasswordBuildsRouteAsync().ConfigureAwait(false);
        await ProxyWithoutUserReturnsNullAsync().ConfigureAwait(false);
        await ProxyCancelThrowsAsync().ConfigureAwait(false);
        await VlessRejectedAsync().ConfigureAwait(false);
        await DisposalReleasesBothAsync().ConfigureAwait(false);
        Harness.Pass("Route: direct/relay null, jump secret+route, managed key, missing workspace, desktop-only, proxy, cancel, vless, disposal");
    }

    private sealed record Context(
        SshRouteResolver Resolver, FakeJumpOpener Jumps, FakeCredentials Credentials, FakeProxyPrompt Prompt);

    private static Context Create()
    {
        var jumps = new FakeJumpOpener();
        var credentials = new FakeCredentials();
        var prompt = new FakeProxyPrompt();
        return new Context(new SshRouteResolver(jumps, credentials, prompt), jumps, credentials, prompt);
    }

    private static Task<SshRoute?> Resolve(SshRouteResolver resolver, TerminalConnectionRequest request) =>
        resolver.ResolveAsync(request, static (_, _, _) => HostKeyDecision.Save, CancellationToken.None);

    private static async Task DirectAndRelayReturnNullAsync()
    {
        Context context = Create();
        Harness.Check(await Resolve(context.Resolver, Fixture.Request(Fixture.Server())).ConfigureAwait(false) is null,
            "直连不需要 SshRoute");
        ServerProfile relay = Fixture.ServerWithRoute(RouteKind.TcpRelay);
        Harness.Check(await Resolve(context.Resolver, Fixture.Request(relay)).ConfigureAwait(false) is null,
            "TcpRelay 不需要 SshRoute");
        Harness.Equal(0, context.Jumps.Calls, "直连/中继不得打开跳板机");
    }

    private static async Task JumpResolvesRouteAndSecretAsync()
    {
        Context context = Create();
        ServerProfile jump = Fixture.JumpServer();
        Workspace workspace = Fixture.WorkspaceWith(jump);
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Jump, jump.Id);
        context.Credentials.Save(jump, "jump-secret");

        SshRoute? route = await Resolve(context.Resolver, Fixture.Request(target, workspace: workspace))
            .ConfigureAwait(false);
        Harness.Check(route is not null, "Jump 必须返回 SshRoute（否则 CreateConnectionInfo 抛「跳板机连接已断开」）");
        Harness.Equal(1, context.Jumps.Calls, "必须调用一次 OpenJump");
        Harness.Equal("jump-secret", context.Jumps.Secret, "跳板机密码必须来自 ISshCredentials");
        Harness.Equal(jump.Id, context.Jumps.Jump?.Id, "跳板机 profile 必须正确");
        Harness.Equal(target.Id, context.Jumps.Destination?.Id, "destination 必须是目标机（主机密钥绑定它）");
        route!.Dispose();
    }

    private static async Task JumpManagedKeyUsesEmptySecretAsync()
    {
        Context context = Create();
        ServerProfile jump = Fixture.JumpServer() with
        {
            Authentication = AuthenticationKind.PrivateKey,
            ManagedKeyId = Guid.NewGuid(),
        };
        Workspace workspace = Fixture.WorkspaceWith(jump);
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Jump, jump.Id);

        SshRoute? route = await Resolve(context.Resolver, Fixture.Request(target, workspace: workspace))
            .ConfigureAwait(false);
        Harness.Check(route is not null, "密钥库跳板机必须能解析");
        Harness.Equal("", context.Jumps.Secret, "ManagedKeyId 非空时 secret 必须是空串（Core 用 SshKeyLibrary.Open）");
        route!.Dispose();
    }

    private static async Task JumpMissingWorkspaceThrowsAsync()
    {
        Context context = Create();
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Jump, Guid.NewGuid());
        await Harness.ThrowsAsync<IOException>(
            () => Resolve(context.Resolver, Fixture.Request(target)), "缺少 Workspace 必须抛 IOException")
            .ConfigureAwait(false);
    }

    private static async Task JumpDesktopOnlyThrowsAsync()
    {
        Context context = Create();
        ServerProfile jump = Fixture.RdpServer();
        Workspace workspace = Fixture.WorkspaceWith(jump);
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Jump, jump.Id);
        await Harness.ThrowsAsync<IOException>(
            () => Resolve(context.Resolver, Fixture.Request(target, workspace: workspace)),
            "桌面专属跳板机必须拒绝（递归能力判定）").ConfigureAwait(false);
        Harness.Equal(0, context.Jumps.Calls, "被拒绝的跳板机不得发起连接");
    }

    private static async Task ProxyPasswordBuildsRouteAsync()
    {
        Context context = Create();
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Socks5, user: "proxyuser");
        SshRoute? route = await Resolve(context.Resolver, Fixture.Request(target)).ConfigureAwait(false);
        Harness.Check(route is not null, "带用户名的 SOCKS5 必须返回 SshRoute（密码在 route 上）");
        Harness.Equal("proxy-password", route!.ProxyPassword, "密码必须写进 SshRoute");
        Harness.Equal(1, context.Prompt.Calls, "必须向 UI 要一次密码");
        Harness.Equal(RouteKind.Socks5, context.Prompt.LastRoute?.Kind, "必须把 RouteSettings 交给 UI");
        route.Dispose();
    }

    private static async Task ProxyWithoutUserReturnsNullAsync()
    {
        Context context = Create();
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Http);
        Harness.Check(await Resolve(context.Resolver, Fixture.Request(target)).ConfigureAwait(false) is null,
            "匿名代理不需要 SshRoute");
        Harness.Equal(0, context.Prompt.Calls, "匿名代理不得弹密码框");
    }

    private static async Task ProxyCancelThrowsAsync()
    {
        Context context = Create();
        context.Prompt.Password = null;
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Http, user: "proxyuser");
        await Harness.ThrowsAsync<IOException>(
            () => Resolve(context.Resolver, Fixture.Request(target)), "取消代理密码必须拒绝连接")
            .ConfigureAwait(false);
    }

    private static async Task VlessRejectedAsync()
    {
        Context context = Create();
        ServerProfile target = Fixture.ServerWithRoute(RouteKind.Vless);
        await Harness.ThrowsAsync<IOException>(
            () => Resolve(context.Resolver, Fixture.Request(target)), "VLESS 必须被纵深防御拒绝")
            .ConfigureAwait(false);
    }

    private static Task DisposalReleasesBothAsync()
    {
        var session = new FakeDisposable();
        var route = new FakeDisposable();
        TerminalChannelDisposal.Release(session, route);
        Harness.Equal(1, session.DisposeCalls, "会话必须释放");
        Harness.Equal(1, route.DisposeCalls, "路由必须与会话一起释放（否则跳板机/隧道泄漏）");

        var onlyRoute = new FakeDisposable();
        TerminalChannelDisposal.Release(null, onlyRoute);
        Harness.Equal(1, onlyRoute.DisposeCalls, "没有会话时路由仍必须释放");
        return Task.CompletedTask;
    }
}
