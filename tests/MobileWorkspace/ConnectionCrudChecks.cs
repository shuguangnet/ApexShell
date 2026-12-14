// tests/MobileWorkspace/ConnectionCrudChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class ConnectionCrudChecks
{
    internal static void Run()
    {
        CrudRoundTrip();
        TreeFilterAndBreadcrumb();
        GroupRules();
        Pass();
    }

    private static void CrudRoundTrip()
    {
        string root = Harness.Temp("crud");
        try
        {
            var directory = Path.Combine(root, "Data");
            Directory.CreateDirectory(directory);
            using var vault = MobileVaultGuard.Create(directory, VaultCredential.Master("master-password-1"));
            PortableCredentials.Create(directory, vault);
            var store = new WorkspaceStore(directory, vault);
            store.Save(new Workspace());

            var repository = new ConnectionRepository(new CoreWorkspacePersistence(store));
            var group = repository.AddGroup("生产", null);
            var nested = repository.AddGroup("华东", group.Id);

            var added = repository.Add(new ConnectionDraft
            {
                Name = "web-01",
                Host = "192.0.2.10",
                Port = 22,
                Username = "deploy",
                GroupId = nested.Id,
                Notes = "由 T4 测试创建",
            }, _ => true);
            Harness.Equal(nested.Id, added.GroupId, "新增连接应落在指定分组");
            Harness.Equal("web-01", repository.Workspace.Servers.Single().Name, "内存状态应更新");

            // 重新加载：证明写盘可用（Core 的加密与 Parse）
            var reloaded = store.Load();
            Harness.Equal(1, reloaded.Servers.Count, "写入后应能读回连接");
            Harness.Equal(2, reloaded.Groups.Count, "写入后应能读回分组");
            Harness.Equal("web-01", reloaded.Servers[0].Name, "连接名应保留");

            // 更新：只改名字，其余字段必须不变
            var updated = repository.Update(reloaded.Servers[0],
                new ConnectionDraft { Name = "web-01-renamed", Host = "192.0.2.10", Port = 22, Username = "deploy", GroupId = nested.Id },
                _ => true);
            Harness.Equal("web-01-renamed", updated.Name, "改名应生效");
            Harness.Equal("由 T4 测试创建", updated.Notes, "未提交的 Notes 应保留（无损合并）");

            // 删除 → 回收站
            var deletion = repository.Delete(new HashSet<Guid> { updated.Id }, new HashSet<Guid>());
            Harness.Equal(1, deletion.Servers, "应删除 1 条连接");
            Harness.Equal(0, deletion.Groups, "不应删除分组");
            Harness.Equal(1, deletion.Standalone.Count, "分组未被删除时应判为 standalone");
            Harness.Equal(1, repository.Workspace.DeletedServers.Count, "连接应进入回收站");
            Harness.Equal(1, repository.Workspace.DeletedAt.Count, "应有删除时间戳");

            // 恢复：父分组仍在 live，因此只恢复连接自身
            var restore = repository.Restore(new HashSet<Guid> { updated.Id }, new HashSet<Guid>());
            Harness.Equal(1, restore.Restored, "应恢复 1 条连接（父分组本来就在）");
            Harness.Equal(0, repository.Workspace.DeletedServers.Count, "回收站应清空");

            // 删除整个分组（含子分组与连接）
            var subtree = repository.Delete(new HashSet<Guid>(), new HashSet<Guid> { group.Id });
            Harness.Equal(2, subtree.Groups, "父分组与子分组应一起删除");
            Harness.Equal(1, subtree.Servers, "分组内的连接应随之删除");
            Harness.Check(subtree.Standalone.Count == 0, "随分组删除的连接不应被判为 standalone");

            var restored = repository.Restore(new HashSet<Guid>(), new HashSet<Guid> { group.Id });
            Harness.Equal(3, restored.Restored, "应恢复父分组 + 子分组 + 1 条连接");
            Harness.Equal(0, repository.Workspace.DeletedGroups.Count, "回收站分组应清空");
            Harness.Pass("ConnectionCrud.CrudRoundTrip");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void TreeFilterAndBreadcrumb()
    {
        var parent = new ServerGroup(Guid.NewGuid(), "研发");
        var child = new ServerGroup(Guid.NewGuid(), "数据库", parent.Id);
        var workspace = new Workspace
        {
            Groups = [parent, child],
            Servers =
            [
                new ServerProfile(Guid.NewGuid(), "alpha", "192.0.2.1", 22, "root", parent.Id),
                new ServerProfile(Guid.NewGuid(), "beta", "192.0.2.2", 22, "root", child.Id, Protocol: ProtocolKind.Rdp),
                new ServerProfile(Guid.NewGuid(), "orphan", "192.0.2.3", 22, "root"),
            ],
        };

        var all = ConnectionTree.Build(workspace);
        Harness.Equal(3, all.AllServers().Count(), "无过滤时应看到全部连接");

        // 搜 "beta"：父链必须保留（桌面 ConnectionIndex.BuildTree 语义）
        var filtered = ConnectionTree.Build(workspace, "beta");
        var root = filtered.Roots.Single();
        Harness.Equal("研发", root.Name, "命中子节点时应保留父分组");
        Harness.Equal("数据库", root.Children.Single().Name, "应保留二级父分组");
        Harness.Equal("beta", root.Children.Single().Children.Single().Name, "应只保留命中的连接");

        // 协议过滤：只命中分组名的分组应被剔除（桌面 include && protocol is null）
        var ssh = ConnectionTree.Build(workspace, string.Empty, ProtocolKind.Ssh);
        Harness.Check(ssh.Roots.All(node => node.Server is not null || node.Children.Count > 0),
            "协议过滤不应留下空分组");
        Harness.Check(ssh.AllServers().All(server => server.Protocol == ProtocolKind.Ssh), "协议过滤应只留 SSH");

        // 面包屑
        Harness.Equal("未分组 / 研发", filtered.Breadcrumb(parent.Id), "一级面包屑");
        Harness.Equal("未分组 / 研发 / 数据库", filtered.Breadcrumb(child.Id), "二级面包屑");

        // 损坏数据：父链成环不得爆栈
        var cycleA = new ServerGroup(Guid.NewGuid(), "A");
        var cycleB = new ServerGroup(Guid.NewGuid(), "B", cycleA.Id);
        var cyclic = new Workspace { Groups = [cycleA with { ParentId = cycleB.Id }, cycleB] };
        var safe = ConnectionTree.Build(cyclic);
        Harness.Check(safe.Roots.Count <= 2, "父链成环时必须被截断而不是无限展开");

        Harness.Pass("ConnectionCrud.TreeFilterAndBreadcrumb");
    }

    private static void GroupRules()
    {
        string root = Harness.Temp("groups");
        try
        {
            var directory = Path.Combine(root, "Data");
            Directory.CreateDirectory(directory);
            using var vault = MobileVaultGuard.Create(directory, VaultCredential.Master("master-password-2"));
            PortableCredentials.Create(directory, vault);
            var store = new WorkspaceStore(directory, vault);
            store.Save(new Workspace());
            var repository = new ConnectionRepository(new CoreWorkspacePersistence(store));

            var a = repository.AddGroup("A", null);
            var b = repository.AddGroup("B", a.Id);

            Harness.Throws<ArgumentException>(() => repository.AddGroup("a", null), "同父同名分组应被拒绝（忽略大小写）");
            Harness.Throws<ArgumentException>(() => repository.AddGroup("  ", null), "空分组名应被拒绝");
            Harness.Throws<ArgumentException>(() => repository.MoveGroup(a.Id, a.Id), "分组不能移动到自身");
            Harness.Throws<ArgumentException>(() => repository.MoveGroup(a.Id, b.Id), "分组不能移动到后代");

            repository.RenameGroup(b.Id, "B2");
            Harness.Equal("B2", repository.Workspace.Groups.Single(g => g.Id == b.Id).Name, "重命名应生效");

            Harness.Pass("ConnectionCrud.GroupRules");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void Pass() => Harness.Pass("ConnectionCrudChecks");
}
