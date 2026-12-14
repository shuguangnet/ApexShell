// src/MobileSecurity/Connections/ConnectionValidation.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 保存前校验。与 <see cref="ServerProfile.ValidateForConnection"/> 的关系：
/// <list type="bullet">
/// <item><b>复用</b>全部字段规则（主机/端口/用户名/跳板机/代理/端口映射/RDP 显示）。</item>
/// <item><b>不复用</b> <c>RequiresProxy</c> 的拦截：那是「连接前」的门槛（Workspace.cs:81），
///       保存时必须允许它存在，否则用户永远改不完一条待确认的连接。</item>
/// <item><b>不复用</b> <c>File.Exists(KeyPath)</c>：移动端沙盒里不可能存在桌面的 Windows 路径，
///       用它校验会把「只想改个名字」的桌面连接判成非法（红线 R4 的隐形杀手）。</item>
/// </list>
/// </summary>
public static class ConnectionValidation
{
    /// <param name="keyExists">库内私钥是否存在（生产实现：<c>id => keys.Entries.ContainsKey(id)</c>）。</param>
    public static void ForSave(ServerProfile profile, Workspace workspace, Func<Guid, bool> keyExists)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(keyExists);

        ServerProfile.NormalizeHost(profile.Host);
        if (profile.Port is < 1 or > 65535) throw new ArgumentException("端口须在 1 到 65535 之间。");
        if (profile.Name.Length is 0 or > 256) throw new ArgumentException("请输入有效的连接名称。");
        if (profile.Name.Any(char.IsControl)) throw new ArgumentException("连接名称包含无效字符。");
        if (profile.Username.Any(char.IsControl)) throw new ArgumentException("用户名包含无效字符。");

        if (profile.Protocol == ProtocolKind.Rdp)
        {
            // 与 Core 同构（Workspace.cs:82-88）：RDP 只允许 Direct/Vless，不要求用户名非空。
            if (profile.Route is { Kind: not (RouteKind.Direct or RouteKind.Vless) })
                throw new ArgumentException("远程桌面仅支持直连或 VLESS，请重新选择。");
            if (profile.Forwards is { Length: > 0 }) throw new ArgumentException("远程桌面不支持端口映射。");
            profile.RdpDisplay?.Validate();
            return;
        }

        if (string.IsNullOrWhiteSpace(profile.Username)) throw new ArgumentException("请填写有效的 SSH 用户名。");

        // 刻意**不**在这里拒绝 `Route.Kind == Vless`：移动端必须允许「只改名/备注/分组」的保存，
        // 否则一条桌面 VLESS 连接在移动端连归类都做不到（红线 R2 的意图是「不改路由」，不是「不能保存」）。
        // 「不能新建或修改 VLESS」由 ConnectionDraft.ValidateRoute 在 RouteMode=Replace 时拦截；
        // 「不能连接 VLESS」由 ConnectionCapabilities.Check 拦截。

        if (profile.Route is { Kind: RouteKind.Jump } jump)
        {
            if (jump.JumpId is not Guid jumpId || jumpId == profile.Id)
                throw new ArgumentException("请选择另一条 SSH 连接作为跳板机。");
            var target = workspace.Servers.Concat(workspace.DeletedServers).FirstOrDefault(s => s.Id == jumpId)
                ?? throw new ArgumentException("请选择另一条 SSH 连接作为跳板机。");
            // 与 SshTransport.cs:65-67 同条件：跳板机必须能直连，且自身可用。
            if (target.Protocol != ProtocolKind.Ssh || target.Route is { Kind: not RouteKind.Direct } ||
                target.RequiresProxy || !ConnectionCapabilities.Check(target, workspace).CanConnect)
                throw new ArgumentException("请选择一台可以直连的 SSH 跳板机。");
        }

        if (profile.Route is { Kind: RouteKind.Http or RouteKind.Socks4 or RouteKind.Socks5 or RouteKind.TcpRelay } proxy)
        {
            ServerProfile.NormalizeHost(proxy.Host);
            if (proxy.Port is < 1 or > 65535) throw new ArgumentException("请填写正确的代理端口。");
        }

        foreach (var rule in profile.Forwards ?? []) rule.Validate();
        if (profile.Forwards is { Length: > 64 }) throw new ArgumentException("单个连接最多 64 条端口映射。");
        if ((profile.Forwards ?? []).GroupBy(rule => (rule.Port, rule.Remote)).Any(group => group.Count() > 1))
            throw new ArgumentException("同一侧有重复的监听端口。");

        if (profile.Authentication == AuthenticationKind.PrivateKey)
        {
            if (profile.ManagedKeyId is Guid id)
            {
                if (!keyExists(id)) throw new ArgumentException("此连接使用的私钥已移除，请重新选择。");
            }
            else if (string.IsNullOrWhiteSpace(profile.KeyPath))
            {
                throw new ArgumentException("请为此连接选择 SSH 私钥。");
            }
            // KeyPath 存在性刻意不检查（见类型注释）。
        }

        // CanonicalName 永不抛（in "catch → utf-8"），必须用 Get 才能探测非法编码（Workspace.cs:263-270）。
        try { TerminalEncodings.Get(profile.Encoding); }
        catch (ArgumentException) { throw new ArgumentException("请选择有效的终端编码。"); }
    }

    /// <summary>连接前：先判能力（RDP/VLESS 在移动端没有实现），再走 Core 的完整校验。</summary>
    public static void ForConnect(ServerProfile profile, Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var availability = ConnectionCapabilities.Check(profile, workspace);
        if (!availability.CanConnect)
            throw new InvalidOperationException(availability.ReasonKey ?? "此连接在当前平台不可用。");
        profile.ValidateForConnection();
    }
}
