// src/MobileSecurity/Connections/ConnectionTree.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>树节点：分组或连接二选一（与桌面 ServerTreeNode 同构，去掉 WPF 绑定）。</summary>
public sealed record ConnectionNode(ServerGroup? Group, ServerProfile? Server, IReadOnlyList<ConnectionNode> Children)
{
    public bool IsGroup => Group is not null;
    public string Name => Group?.Name ?? Server!.Name;
    public int Depth { get; init; }
    public int Count { get; init; }          // 分组：后代连接数；连接：1
    public string Subtitle => Server?.Endpoint ?? "";
    public bool IsDeleted { get; init; }
}

/// <summary>
/// 分组树/搜索/面包屑。逐条复刻 <c>src/App/ConnectionIndex.cs</c> 的语义（不引用 WPF）：
/// <list type="number">
/// <item>排序用 <see cref="StringComparer.CurrentCultureIgnoreCase"/>（桌面口径）</item>
/// <item>空过滤串 = 全部；非空 = 名称/端点/用户名 <c>Contains(OrdinalIgnoreCase)</c></item>
/// <item>子节点命中 → 父链保留；分组名命中 → 整枝保留</item>
/// <item>协议过滤时「只命中分组名」的枝被剔除（与桌面 <c>include &amp;&amp; protocol is null</c> 一致）</item>
/// <item>父链成环（损坏数据）用 <c>seen</c> 截断，不递归爆栈</item>
/// </list>
/// </summary>
public sealed class ConnectionTree
{
    private readonly Dictionary<Guid, ServerGroup> groups;
    private readonly List<ConnectionNode> roots;

    private ConnectionTree(IReadOnlyList<ConnectionNode> roots, IReadOnlyList<ServerProfile> ungrouped,
        Dictionary<Guid, ServerGroup> groups)
    {
        this.roots = [.. roots];
        Ungrouped = ungrouped;
        this.groups = groups;
    }

    public IReadOnlyList<ConnectionNode> Roots => roots;
    public IReadOnlyList<ServerProfile> Ungrouped { get; }

    public static ConnectionTree Build(Workspace workspace, string filter = "", ProtocolKind? protocol = null,
        bool showDeleted = false)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        filter ??= string.Empty;

        var live = workspace.Groups.ToLookup(g => g.ParentId);
        var liveHosts = workspace.Servers.Where(MatchesProtocol).ToLookup(s => s.GroupId);

        var deletedGroups = workspace.DeletedGroups.DistinctBy(g => g.Id).ToDictionary(g => g.Id);
        // 与桌面一致：已删除项的父引用只在「同批删除」时有效，并在成环处断一条边。
        Guid? DeletedParent(Guid id, Guid? parent) =>
            parent is Guid key && deletedGroups.ContainsKey(key) && workspace.SameRemoval(id, key) ? key : null;

        var deletedParents = new Dictionary<Guid, Guid?>();
        var path = new HashSet<Guid>();
        foreach (var start in deletedGroups.Values)
        {
            path.Clear();
            var group = start;
            while (deletedParents.TryAdd(group.Id, null))
            {
                path.Add(group.Id);
                if (DeletedParent(group.Id, group.ParentId) is not Guid parent || path.Contains(parent)) break;
                deletedParents[group.Id] = parent;
                group = deletedGroups[parent];
            }
        }

        var nodes = BuildBranch(null, filter.Length == 0, 0, live, liveHosts, live: true);
        if (showDeleted)
            nodes.AddRange(BuildBranch(null, filter.Length == 0, 0,
                workspace.DeletedGroups.ToLookup(g => deletedParents[g.Id]),
                workspace.DeletedServers.Where(MatchesProtocol).ToLookup(s => DeletedParent(s.Id, s.GroupId)),
                live: false));

        var index = workspace.Groups.Concat(workspace.DeletedGroups).DistinctBy(g => g.Id)
            .ToDictionary(g => g.Id);
        var ungrouped = workspace.Servers.Where(s => s.GroupId is null).ToArray();
        return new(nodes, ungrouped, index);

        bool Matches(string value) => value.Contains(filter, StringComparison.OrdinalIgnoreCase);

        bool MatchesProtocol(ServerProfile server) => protocol is null || protocol == server.Protocol;

        List<ConnectionNode> BuildBranch(Guid? parent, bool includeAll, int depth,
            ILookup<Guid?, ServerGroup> folders, ILookup<Guid?, ServerProfile> hosts, bool live)
        {
            var seen = new HashSet<Guid>();
            var output = new List<ConnectionNode>();
            Walk(parent, includeAll, depth);
            return output;

            void Walk(Guid? groupId, bool include, int level)
            {
                IEnumerable<T> Ordered<T>(IEnumerable<T> items, Func<T, string> name) =>
                    // 已删除的根保持原顺序（桌面同样是「回收站按删除批次顺序」）。
                    !live && groupId is null ? items : items.OrderBy(name, StringComparer.CurrentCultureIgnoreCase);

                foreach (var folder in Ordered(folders[groupId], g => g.Name))
                {
                    if (!seen.Add(folder.Id)) continue;   // 防环 + 防重复
                    bool self = include || Matches(folder.Name);
                    var before = output.Count;
                    Walk(folder.Id, self, level + 1);
                    var children = output.GetRange(before, output.Count - before);
                    if ((self && protocol is null) || children.Count > 0)
                        output.Insert(before, new ConnectionNode(folder, null, children)
                        {
                            Depth = level, IsDeleted = !live,
                            Count = children.Sum(c => c.IsGroup ? c.Count : 1),
                        });
                }

                foreach (var host in Ordered(hosts[groupId], s => s.Name))
                {
                    if (!include && !Matches(host.Name) && !Matches(host.Endpoint) && !Matches(host.Username)) continue;
                    output.Add(new ConnectionNode(null, host, []) { Depth = level, Count = 1, IsDeleted = !live });
                }
            }
        }
    }

    /// <summary>从「未分组 / 全部」到指定分组的路径，用于面包屑。父引用损坏时截断。</summary>
    public IReadOnlyList<ServerGroup> PathTo(Guid? groupId)
    {
        var result = new List<ServerGroup>();
        var seen = new HashSet<Guid>();
        var cursor = groupId;
        while (cursor is Guid id && groups.TryGetValue(id, out var group) && seen.Add(id))
        {
            result.Insert(0, group);
            cursor = group.ParentId;
        }
        return result;
    }

    /// <summary>面包屑文本。根标签由 UI 传入（默认「未分组」），分隔符与桌面导入路径一致。</summary>
    public string Breadcrumb(Guid? groupId, string rootLabel = "未分组") =>
        string.Join(" / ", new[] { rootLabel }.Concat(PathTo(groupId).Select(g => g.Name)));

    /// <summary>当前分组的直接子项（列表页用）。groupId == null 时返回根层分组 + 未分组连接。</summary>
    public IReadOnlyList<ConnectionNode> Children(Guid? groupId) =>
        groupId is null ? roots : Find(roots, groupId.Value)?.Children ?? [];

    /// <summary>某分组（含后代）的全部连接，按树的显示顺序。供「整组连接」「统计」使用。</summary>
    public IEnumerable<ServerProfile> Flatten(Guid? groupId)
    {
        IEnumerable<ConnectionNode> source = Children(groupId);
        return FlattenNodes(source);

        static IEnumerable<ServerProfile> FlattenNodes(IEnumerable<ConnectionNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.Server is { } server) yield return server;
                foreach (var nested in FlattenNodes(node.Children)) yield return nested;
            }
        }
    }

    public IEnumerable<ServerProfile> AllServers() => Flatten(null);

    /// <summary>下拉框用的「分组路径」选项（新建/编辑连接时选择归属）。</summary>
    public IReadOnlyList<(Guid? Id, string Label)> GroupChoices(string rootLabel = "未分组")
    {
        var result = new List<(Guid? Id, string Label)> { (null, rootLabel) };
        void Visit(IEnumerable<ConnectionNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.Group is not { } group) continue;
                result.Add((group.Id, Breadcrumb(group.Id, rootLabel)));
                Visit(node.Children);
            }
        }
        Visit(roots);
        return result;
    }

    private static ConnectionNode? Find(IEnumerable<ConnectionNode> nodes, Guid id)
    {
        foreach (var node in nodes)
        {
            if (node.Group?.Id == id) return node;
            if (Find(node.Children, id) is { } nested) return nested;
        }
        return null;
    }
}
