// src/MobileSecurity/Connections/ConnectionTrash.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>回收站的只读视图与倒计时。保留期硬绑定 Core 的 30 天（Workspace.cs:124），不另设常量。</summary>
public static class ConnectionTrash
{
    /// <summary>与 <c>Workspace.ExpireDeleted</c> 里的 <c>now.AddDays(-30)</c> 保持一致。</summary>
    public const int RetentionDays = 30;

    public static DateTimeOffset? DeletedAt(Workspace workspace, Guid id) =>
        workspace.DeletedAt.TryGetValue(id, out var at) ? at : null;

    public static DateTimeOffset? ExpiresAt(Workspace workspace, Guid id) =>
        DeletedAt(workspace, id)?.AddDays(RetentionDays);

    /// <summary>剩余天数（向上取整，最小 0）。已到期返回 0。</summary>
    public static int DaysRemaining(Workspace workspace, Guid id, DateTimeOffset now)
    {
        if (ExpiresAt(workspace, id) is not { } expires) return 0;
        var remaining = expires - now;
        return remaining <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(remaining.TotalDays);
    }

    /// <summary>回收站条目（连接 + 分组），按删除时间倒序（最近删除在前）。</summary>
    public static IReadOnlyList<(Guid Id, string Name, bool IsGroup, DateTimeOffset DeletedAt)> Entries(
        Workspace workspace, DateTimeOffset now)
    {
        var rows = new List<(Guid, string, bool, DateTimeOffset)>();
        foreach (var group in workspace.DeletedGroups.DistinctBy(g => g.Id))
            if (DeletedAt(workspace, group.Id) is { } at)
                rows.Add((group.Id, group.Name, true, at));
        foreach (var server in workspace.DeletedServers)
            if (DeletedAt(workspace, server.Id) is { } at)
                rows.Add((server.Id, server.Name, false, at));
        _ = now;
        return rows.OrderByDescending(row => row.Item4).ToArray();
    }

    /// <summary>
    /// 回收站中「凭据仍在」的连接（随分组删除的）。单独删除的连接在删除时已清凭据（F2）。
    /// 恢复前用于提示「登录密码仍保留 / 需要重新输入」。
    /// </summary>
    public static bool HasRetainedCredential(Workspace workspace, ServerProfile server) =>
        server.GroupId is not Guid parent || workspace.SameRemoval(server.Id, parent);
}
