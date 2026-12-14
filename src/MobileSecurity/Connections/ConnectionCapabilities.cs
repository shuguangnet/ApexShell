// src/MobileSecurity/Connections/ConnectionCapabilities.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum MobileSupport
{
    Supported,
    DesktopOnly,
}

/// <summary>
/// 一条连接在移动端的可用性。<see cref="ReasonKey"/> 是**中文原文**（与 Core/桌面词表同一套键），
/// UI 层用 <c>MobileStrings.T(ReasonKey)</c> 翻译。不用 enum 消息的原因：T2 的 <c>MobileStrings</c>
/// 词表以「中文原文」为键，返回原文才能命中 32 个既有词表。
/// </summary>
public sealed record MobileAvailability(MobileSupport Support, string? ReasonKey = null, string? DetailKey = null)
{
    public bool CanConnect => Support == MobileSupport.Supported;

    public static MobileAvailability Supported { get; } = new(MobileSupport.Supported);

    public static MobileAvailability DesktopOnly(string reasonKey, string? detailKey = null) =>
        new(MobileSupport.DesktopOnly, reasonKey, detailKey);
}

/// <summary>
/// 移动端能力判定的**唯一数据源**（§0.4 的代码化）。UI 不得自己写 <c>== RouteKind.Vless</c> 分支，
/// 否则「一处禁用、另一处放行」的裂缝迟早出现。
/// </summary>
public static class ConnectionCapabilities
{
    /// <summary>Core 原文（SshTransport.cs:95）。逐字相同 → 直接命中既有译文。</summary>
    public const string RdpReasonKey = "该连接应使用 Windows 远程桌面。";

    /// <summary>Core 原文（SshTransport.cs:67）。跳板机不可直连时复用。</summary>
    public const string JumpReasonKey = "请选择一台可以直连的 SSH 跳板机。";

    /// <summary>移动端新增词条（§1.7.8）。</summary>
    public const string VlessReasonKey = "该连接使用 VLESS 节点，移动端暂不支持连接。";

    public const string VlessDetailKey = "请在桌面版使用此连接，或在桌面版把网络路径改为直连后再同步。";

    /// <summary>移动端新增词条：编辑时对桌面专属字段的说明。</summary>
    public const string DesktopFieldsLockedKey = "此连接的桌面专属设置已原样保留，移动端不会修改它。";

    /// <summary>移动端新增词条：桌面文件私钥（KeyPath）在移动端无法打开。</summary>
    public const string DesktopKeyReasonKey = "此连接使用桌面本机的私钥文件，请在移动端重新选择一把已导入的私钥。";

    public static MobileAvailability Check(ServerProfile? server, Workspace? workspace = null)
    {
        if (server is null) return MobileAvailability.Supported;
        if (server.Protocol == ProtocolKind.Rdp)
            return MobileAvailability.DesktopOnly(RdpReasonKey, VlessDetailKey);
        if (server.Route is { Kind: RouteKind.Vless } vless)
            return MobileAvailability.DesktopOnly(VlessReasonKey, VlessDetailKey);
        if (server.Authentication == AuthenticationKind.PrivateKey && server.ManagedKeyId is null &&
            !string.IsNullOrWhiteSpace(server.KeyPath))
            // 桌面用「文件私钥」的连接：Windows 路径在 iOS/Android 沙盒里不可能存在（ValidateForConnection
            // 的 File.Exists 因此永远为假）。移动端可修复：从密钥库选一把 → ManagedKeyId 非空即恢复可用。
            return MobileAvailability.DesktopOnly(DesktopKeyReasonKey);
        if (server.Route is { Kind: RouteKind.Jump, JumpId: Guid jumpId })
        {
            if (workspace is null) return MobileAvailability.Supported;
            var jump = workspace.Servers.FirstOrDefault(s => s.Id == jumpId);
            if (jump is null) return MobileAvailability.DesktopOnly(JumpReasonKey);
            if (jump.Protocol != ProtocolKind.Ssh || jump.Route is { Kind: not RouteKind.Direct } || jump.RequiresProxy)
                return MobileAvailability.DesktopOnly(JumpReasonKey);
            // 跳板机自身若也是桌面专属（例如 VLESS），整条链路不可用。
            return Check(jump, workspace).CanConnect
                ? MobileAvailability.Supported
                : MobileAvailability.DesktopOnly(JumpReasonKey);
        }
        if (server.RequiresProxy)
            return MobileAvailability.DesktopOnly("请在连接设置中指定网络路径或确认可以直连。");
        return MobileAvailability.Supported;
    }

    /// <summary>能否编辑「网络路径」区块（VLESS 的 ProtectedNode 只能由桌面改）。</summary>
    public static bool CanEditRoute(ServerProfile server) =>
        server.Protocol == ProtocolKind.Ssh && server.Route is not { Kind: RouteKind.Vless };

    public static bool CanEditForwards(ServerProfile server) => server.Protocol == ProtocolKind.Ssh;

    /// <summary>协议不可切换：移动端不提供 RDP↔SSH 的入口（红线 R1/R5）。</summary>
    public static bool CanEditProtocol(ServerProfile server) => false;

    /// <summary>列表/详情页要展示的「桌面专属」标记文案；支持时返回 null。</summary>
    public static string? Badge(ServerProfile server) => Check(server) switch
    {
        { Support: MobileSupport.DesktopOnly, ReasonKey: { } reason } => reason,
        _ => null,
    };
}
