// tests/MobileWorkspace/TrashChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class TrashChecks
{
    internal static void Run()
    {
        SameBatchSharesTimestamp();
        ExpiresExactlyAtThirtyDays();
        RestoreRecreatesPathOnly();
        NameConflictBlocksBranch();
        StandaloneDeletionForgetsCredential();
        Harness.Pass("TrashChecks");
    }

    private static (Workspace Workspace, ServerGroup Parent, ServerGroup Child, ServerProfile Leaf, ServerProfile Standalone) Fixture()
    {
        var parent = new ServerGroup(Guid.NewGuid(), "父");
        var child = new ServerGroup(Guid.NewGuid(), "子", parent.Id);
        var leaf = new ServerProfile(Guid.NewGuid(), "组内连接", "192.0.2.1", 22, "root", child.Id);
        var standalone = new ServerProfile(Guid.NewGuid(), "独立连接", "192.0.2.2", 22, "root");
        var workspace = new Workspace { Groups = [parent, child], Servers = [leaf, standalone] };
        return (workspace, parent, child, leaf, standalone);
    }

    private static void SameBatchSharesTimestamp()
    {
        var (workspace, parent, child, leaf, standalone) = Fixture();
        var next = workspace.Copy();
        next.MoveToDeleted(new HashSet<Guid> { leaf.Id }, new HashSet<Guid> { parent.Id });

        Harness.Equal(2, next.DeletedGroups.Count, "父与子应一起进回收站");
        Harness.Equal(1, next.DeletedServers.Count, "随分组删除的连接应进回收站");
        Harness.Equal(1, next.DeletedAt.Values.Distinct().Count(), "同批删除共享同一个时间戳");
        Harness.Equal(3, next.DeletedAt.Count, "三个条目都应有时间戳");
        Harness.Check(next.SameRemoval(leaf.Id, child.Id), "连接与所在分组应被识别为同批删除");
        Harness.Equal(1, next.Servers.Count, "未涉及的连接应留在原处");
        Harness.Equal(standalone.Id, next.Servers[0].Id, "留在原处的应是独立连接");
        Harness.Pass("Trash.SameBatchSharesTimestamp");
    }

    private static void ExpiresExactlyAtThirtyDays()
    {
        var (workspace, parent, _, leaf, _) = Fixture();
        var next = workspace.Copy();
        next.MoveToDeleted(new HashSet<Guid> { leaf.Id }, new HashSet<Guid> { parent.Id });
        var cutoff = next.DeletedAt[parent.Id].AddDays(ConnectionTrash.RetentionDays);
        Harness.Equal(1, ConnectionTrash.DaysRemaining(next, parent.Id, cutoff.AddDays(-1)), "到期前一天应显示 1 天");
        Harness.Equal(0, ConnectionTrash.DaysRemaining(next, parent.Id, cutoff), "到期当天应显示 0 天");

        next.ExpireDeleted(cutoff.AddTicks(-1));
        Harness.Equal(3, next.DeletedAt.Count, "未到期时不得清理");

        next.ExpireDeleted(cutoff);
        Harness.Equal(0, next.DeletedGroups.Count, "到期后分组应被清理");
        Harness.Equal(0, next.DeletedServers.Count, "到期后连接应被清理");
        Harness.Equal(0, next.DeletedAt.Count, "到期后时间戳应一并清理");
        Harness.Pass("Trash.ExpiresExactlyAtThirtyDays");
    }

    private static void RestoreRecreatesPathOnly()
    {
        var parent = new ServerGroup(Guid.NewGuid(), "父");
        var child = new ServerGroup(Guid.NewGuid(), "子", parent.Id);
        var leaf = new ServerProfile(Guid.NewGuid(), "组内连接", "192.0.2.1", 22, "root", child.Id);
        var sibling = new ServerProfile(Guid.NewGuid(), "同组兄弟", "192.0.2.2", 22, "root", child.Id);
        var workspace = new Workspace { Groups = [parent, child], Servers = [leaf, sibling] };

        var next = workspace.Copy();
        next.MoveToDeleted(new HashSet<Guid> { leaf.Id, sibling.Id }, new HashSet<Guid> { parent.Id });
        Harness.Equal(2, next.DeletedServers.Count, "两条连接都应进回收站");

        // 只选一条连接恢复。Core 的注释是「Restoring one nested row also restores its path,
        // but not its siblings.」（Workspace.Trash.cs:46-47）—— 这里就是它的可执行版本。
        int restored = next.RestoreDeleted(new HashSet<Guid> { leaf.Id }, new HashSet<Guid>(), out int requested);

        Harness.Equal(3, requested, "请求数应为：父分组 + 子分组 + 选中连接");
        Harness.Equal(3, restored, "应恢复父路径与选中连接");
        Harness.Equal(2, next.Groups.Count, "父分组应一并恢复");
        Harness.Equal(0, next.DeletedGroups.Count, "两个分组都应离开回收站");
        Harness.Equal(1, next.DeletedServers.Count, "兄弟连接不应被顺带恢复");
        Harness.Equal(sibling.Id, next.DeletedServers[0].Id, "留在回收站的应是兄弟");
        Harness.Equal(1, next.Servers.Count, "只应恢复选中的那一条");
        Harness.Equal(child.Id, next.Servers[0].GroupId, "恢复后应回到原子分组");
        Harness.Pass("Trash.RestoreRecreatesPathOnly");
    }

    private static void NameConflictBlocksBranch()
    {
        var (workspace, parent, child, leaf, _) = Fixture();
        var next = workspace.Copy();
        next.MoveToDeleted(new HashSet<Guid> { leaf.Id }, new HashSet<Guid> { parent.Id });
        // 用同名分组占位（模拟桌面上已新建同名「父」）
        next.Groups.Add(new ServerGroup(Guid.NewGuid(), "父"));

        int restored = next.RestoreDeleted(new HashSet<Guid>(), new HashSet<Guid> { parent.Id });
        Harness.Equal(0, restored, "同名冲突应阻断整枝，不恢复任何条目");
        Harness.Equal(2, next.DeletedGroups.Count, "被阻断的分组应留在回收站");
        Harness.Check(next.Servers.All(s => s.GroupId != child.Id), "子连接不得被摊平到根");
        Harness.Pass("Trash.NameConflictBlocksBranch");
    }

    private static void StandaloneDeletionForgetsCredential()
    {
        string root = Harness.Temp("trash-cred");
        try
        {
            var directory = Path.Combine(root, "Data");
            Directory.CreateDirectory(directory);
            using var vault = MobileVaultGuard.Create(directory, VaultCredential.Master("master-password-3"));
            PortableCredentials.Create(directory, vault);
            var store = new WorkspaceStore(directory, vault);

            var (workspace, parent, child, leaf, standalone) = Fixture();
            store.Save(workspace);

            var repository = new ConnectionRepository(new CoreWorkspacePersistence(store));
            var credentials = new MobileCredentials(new PortableCredentials(directory, vault));
            var service = new ConnectionEditorService(repository, credentials, new SshKeyLibrary(directory, vault));
            credentials.Save(leaf, "leaf-secret");
            credentials.Save(standalone, "standalone-secret");

            // 单独删除 → 凭据必须被清
            var single = service.Delete(new HashSet<Guid> { standalone.Id }, new HashSet<Guid>());
            Harness.Equal(1, single.Outcome.Standalone.Count, "单独删除应被识别为 standalone");
            Harness.Equal(0, single.CredentialFailures, "正常路径下凭据清理不应失败");
            Harness.Check(!credentials.HasPassword(standalone), "单独删除应清除凭据（F2）");
            Harness.Check(credentials.HasPassword(leaf), "未涉及的连接凭据不得被动到");

            // 随分组删除 → 凭据保留
            service.Delete(new HashSet<Guid>(), new HashSet<Guid> { parent.Id });
            Harness.Check(credentials.HasPassword(leaf), "随分组删除应保留凭据（F2，30 天内可恢复）");
            Harness.Check(ConnectionTrash.HasRetainedCredential(repository.Workspace, repository.Workspace.DeletedServers.Single(s => s.Id == leaf.Id)),
                "回收站应标记该连接仍保留凭据");

            Harness.Pass("Trash.StandaloneDeletionForgetsCredential");
        }
        finally { Harness.Cleanup(root); }
    }
}
