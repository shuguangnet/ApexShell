// src/MobileSecurity/Connections/JumpHosts.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>跳板机候选。与桌面 <c>ServerEditor.xaml.cs:124-126</c> 的过滤条件逐字一致。</summary>
public static class JumpHosts
{
    /// <param name="selfId">正在编辑的连接（排除自己，Core 也禁止自引用）。</param>
    public static IReadOnlyList<ServerProfile> Candidates(Workspace workspace, Guid? selfId)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return workspace.Servers
            .Where(s => s.Id != selfId)
            .Where(s => s.Protocol == ProtocolKind.Ssh)
            .Where(s => s.Route is null or { Kind: RouteKind.Direct })
            .Where(s => !s.RequiresProxy)
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// 保存时的完整校验（比 <see cref="Candidates"/> 更严：还要求跳板机自身在移动端可用）。
    /// 与 <c>SshTransport.OpenJumpAsync</c>（SshTransport.cs:63-67）的运行时条件对齐。
    /// </summary>
    public static void Validate(Workspace workspace, ServerProfile connection, ServerProfile? jump)
    {
        if (connection.Route is not { Kind: RouteKind.Jump } route) return;
        if (route.JumpId is not Guid id || id == connection.Id)
            throw new ArgumentException("请选择另一条 SSH 连接作为跳板机。");
        if (jump is null || jump.Id != id) throw new ArgumentException("请选择另一条 SSH 连接作为跳板机。");
        if (jump.Protocol != ProtocolKind.Ssh || jump.Route is { Kind: not RouteKind.Direct } || jump.RequiresProxy)
            throw new ArgumentException("请选择一台可以直连的 SSH 跳板机。");
        if (!ConnectionCapabilities.Check(jump, workspace).CanConnect)
            throw new ArgumentException("请选择一台可以直连的 SSH 跳板机。");
    }

    /// <summary>「这条连接是否被别的连接当作跳板机」（删除/改路由前提示用）。</summary>
    public static IReadOnlyList<ServerProfile> Dependents(Workspace workspace, Guid jumpId) =>
        workspace.Servers.Where(s => s.Protocol == ProtocolKind.Ssh &&
            s.Route is { Kind: RouteKind.Jump, JumpId: Guid id } && id == jumpId).ToArray();
}
