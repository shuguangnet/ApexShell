// src/MobileSecurity/Connections/ConnectionRepository.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>删除结果：<see cref="Standalone"/> 是「未随分组删除」的连接，调用方必须清除其凭据（F2）。</summary>
public sealed record DeletionOutcome(int Servers, int Groups, IReadOnlyList<ServerProfile> Standalone);

public sealed record RestoreOutcome(int Restored, int Requested);

/// <summary>
/// 连接/分组的内存仓库 + 持久化门面。所有变更都走「Copy → 改 → Save → 换引用」，
/// 与桌面 <c>MainWindow.Commit</c> 同语义：保存失败时内存状态不变。
/// </summary>
public sealed class ConnectionRepository
{
    private readonly IWorkspacePersistence persistence;

    public ConnectionRepository(IWorkspacePersistence persistence)
    {
        ArgumentNullException.ThrowIfNull(persistence);
        this.persistence = persistence;
        Workspace = persistence.Load();
    }

    public Workspace Workspace { get; private set; }

    /// <summary>每次成功保存递增，供 UI 判断是否需要刷新。</summary>
    public int Revision { get; private set; }

    // ── 连接 ──────────────────────────────────────────────────────────────────

    public ServerProfile Add(ConnectionDraft draft, Func<Guid, bool> keyExists, Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(keyExists);
        var profile = draft.Apply(original: null, id ?? Guid.NewGuid());
        ConnectionValidation.ForSave(profile, Workspace, keyExists);
        var next = Workspace.Copy();
        next.Servers.Add(profile);
        Commit(next);
        return profile;
    }

    /// <summary>
    /// 编辑连接。<paramref name="draft"/> 未涉及的字段一律从 <paramref name="original"/> 继承
    /// （RDP/VLESS/Forwards/ImportNote 等桌面字段因此**不可能**被抹除，见 §1.7）。
    /// </summary>
    public ServerProfile Update(ServerProfile original, ConnectionDraft draft, Func<Guid, bool> keyExists)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(keyExists);
        var next = Workspace.Copy();
        int index = next.Servers.FindIndex(s => s.Id == original.Id);
        if (index < 0) throw new IOException("连接已不存在，请刷新列表。");
        var updated = draft.Apply(next.Servers[index], next.Servers[index].Id);
        ConnectionValidation.ForSave(updated, next, keyExists);
        next.Servers[index] = updated;
        Commit(next);
        return updated;
    }

    /// <summary>删除到回收站。返回的 <see cref="DeletionOutcome.Standalone"/> 需调用方清凭据。</summary>
    public DeletionOutcome Delete(IReadOnlySet<Guid> serverIds, IReadOnlySet<Guid> groupIds)
    {
        ArgumentNullException.ThrowIfNull(serverIds);
        ArgumentNullException.ThrowIfNull(groupIds);
        var beforeDeleted = Workspace.DeletedServers.Count;
        var next = Workspace.Copy();
        next.MoveToDeleted(serverIds, groupIds);

        var added = next.DeletedServers.Skip(beforeDeleted).ToArray();
        int groups = next.DeletedGroups.Count - Workspace.DeletedGroups.Count;
        if (added.Length == 0 && groups == 0) return new(0, 0, []);

        // 桌面的 Standalone 判定（MainWindow.xaml.cs:596）：父分组没有同批删除 → 单独删除。
        var standalone = added
            .Where(s => s.GroupId is not Guid parent || !next.SameRemoval(s.Id, parent))
            .ToArray();
        Commit(next);
        return new(added.Length, groups, standalone);
    }

    public RestoreOutcome Restore(IReadOnlySet<Guid> serverIds, IReadOnlySet<Guid> groupIds)
    {
        var next = Workspace.Copy();
        int restored = next.RestoreDeleted(serverIds, groupIds, out int requested);
        if (restored == 0) return new(0, requested);
        Commit(next);
        return new(restored, requested);
    }

    // ── 分组 ──────────────────────────────────────────────────────────────────

    public ServerGroup AddGroup(string name, Guid? parentId)
    {
        name = NormalizeGroupName(name);
        EnsureParent(parentId);
        EnsureUniqueGroupName(name, parentId, null);
        var group = new ServerGroup(Guid.NewGuid(), name, parentId);
        var next = Workspace.Copy();
        next.Groups.Add(group);
        Commit(next);
        return group;
    }

    public void RenameGroup(Guid id, string name)
    {
        name = NormalizeGroupName(name);
        var next = Workspace.Copy();
        int index = next.Groups.FindIndex(g => g.Id == id);
        if (index < 0) throw new IOException("分组已不存在，请刷新列表。");
        var group = next.Groups[index];
        EnsureUniqueGroupName(name, group.ParentId, id);
        next.Groups[index] = group with { Name = name };
        Commit(next);
    }

    public void MoveGroup(Guid id, Guid? parentId)
    {
        if (parentId == id) throw new ArgumentException("分组不能移动到自身之下。");
        EnsureParent(parentId);
        var next = Workspace.Copy();
        int index = next.Groups.FindIndex(g => g.Id == id);
        if (index < 0) throw new IOException("分组已不存在，请刷新列表。");
        if (parentId is Guid target && Descendants(next, id).Contains(target))
            throw new ArgumentException("分组不能移动到自己的子分组之下。");
        var group = next.Groups[index];
        EnsureUniqueGroupName(group.Name, parentId, id);
        next.Groups[index] = group with { ParentId = parentId };
        Commit(next);
    }

    public void MoveServer(Guid id, Guid? groupId)
    {
        EnsureParent(groupId);
        var next = Workspace.Copy();
        int index = next.Servers.FindIndex(s => s.Id == id);
        if (index < 0) throw new IOException("连接已不存在，请刷新列表。");
        next.Servers[index] = next.Servers[index] with { GroupId = groupId };
        Commit(next);
    }

    // ── 过期与保存 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 主动清扫 30 天到期的回收站项。返回是否写入磁盘。
    /// <para>
    /// 注意 <c>ExpireDeleted</c> 会给「缺失时间戳」的旧数据补时间戳（Workspace.cs:111-130），
    /// 因此即使没有项被删也可能产生变化 → 用前后快照判断，避免无意义的写入与 .bak。
    /// </para>
    /// </summary>
    public bool SweepExpired(DateTimeOffset now)
    {
        var before = Snapshot(Workspace);
        var next = Workspace.Copy();
        next.ExpireDeleted(now);
        if (Snapshot(next) == before) return false;
        Commit(next);
        return true;
    }

    public void Save() => Commit(Workspace.Copy());

    private void Commit(Workspace next)
    {
        persistence.Save(next);
        Workspace = next;
        Revision++;
    }

    private void EnsureParent(Guid? parentId)
    {
        if (parentId is Guid id && Workspace.Groups.All(g => g.Id != id))
            throw new ArgumentException("父分组已不存在，请刷新后重试。");
    }

    private void EnsureUniqueGroupName(string name, Guid? parentId, Guid? self)
    {
        if (Workspace.Groups.Any(g => g.Id != self && g.ParentId == parentId &&
            g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("这个位置已有同名分组。");
    }

    private static string NormalizeGroupName(string? name)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0) throw new ArgumentException("请输入有效的目录名称。");
        if (name.Length > 100) throw new ArgumentException("分组名称不能超过 100 个字符。");
        if (name.Any(char.IsControl)) throw new ArgumentException("请输入有效的目录名称。");
        return name;
    }

    private static HashSet<Guid> Descendants(Workspace workspace, Guid root)
    {
        var children = workspace.Groups.ToLookup(g => g.ParentId);
        var seen = new HashSet<Guid> { root };
        var queue = new Queue<Guid>([root]);
        while (queue.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (seen.Add(child.Id)) queue.Enqueue(child.Id);
        return seen;
    }

    private static string Snapshot(Workspace workspace) => string.Join("|",
        workspace.DeletedServers.Select(s => s.Id).OrderBy(id => id)
            .Concat(workspace.DeletedGroups.Select(g => g.Id).OrderBy(id => id))
            .Concat(workspace.DeletedAt.OrderBy(pair => pair.Key).Select(pair => pair.Value.UtcTicks.ToString())));
}
