// src/Mobile/Platform/Terminal/TerminalRuntime.cs（新增，MAUI 层）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 唯一的终端组合根。对应 T3 的 <see cref="WorkspaceComposition"/>（Pins / KeyLibrary / Credentials）
/// 与 T4 的 <see cref="ConnectionCapabilities"/>。
/// <para>
/// 不做任何存储/解密动作：vault 已由 T3 的 <c>VaultService</c> 解锁。
/// 指纹的落盘由 Core 的 <c>HostPins.VerifyInteractive</c> 完成；这里只接 UI 回调（§1.9）。
/// </para>
/// <para>
/// 路由（跳板机 / 代理密码）必须装配：没有 <see cref="SshRouteResolver"/> 时，
/// <c>RouteKind.Jump</c> 的连接会在 <c>CreateConnectionInfo</c> 直接抛异常（F11）。
/// </para>
/// </summary>
internal static class TerminalRuntime
{
    internal static TerminalSessionController Create(
        WorkspaceComposition composition,
        TerminalViewSlot slot,
        ITerminalUiCommands ui,
        ITerminalHostKeyPrompt hostKeyPrompt,
        ITerminalProxyPasswordPrompt? proxyPrompt = null)
    {
        var transport = new SshTransport(composition.Pins, composition.KeyLibrary);
        var resolver = new SshRouteResolver(
            new SshTransportJumpOpener(transport), composition.Credentials, proxyPrompt);
        var factory = new SshTerminalChannelFactory(transport, resolver);
        var policy = new MobileHostKeyPolicy(hostKeyPrompt);
        return new TerminalSessionController(
            factory,
            slot,
            (identity, previous, token) => policy.Decide(identity, previous, token),
            composition.Credentials,
            ui,
            MobileStrings.T);
    }
}
