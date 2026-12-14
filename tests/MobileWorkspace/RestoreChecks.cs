// tests/MobileWorkspace/RestoreChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class RestoreChecks
{
    private const string HeaderPassword = "header-master-pw";
    private const string BackupPassword = "backup-password";

    internal static void Run()
    {
        PreviewReportsSummary();
        PreviewRejectsWrongPassword();
        ImportInstallsAndParksOldData();
        ImportNormalizesUnprotectedArchive();
        ImportRollsBackWhenSecondMoveFails();
        ImportKeepsDataWhenBackupIsCorrupt();
        RecoverRollsBackAfterCrashBetweenMoves();
        RecoverKeepsNewDataAfterInstall();
        RollbackRestoresPreviousWorkspace();
        SetupRollsBackWhenKeystoreFails();
        Harness.Pass("RestoreChecks");
    }

    // ── 夹具 ──────────────────────────────────────────────────────────────────

    private static string CreateSourceWorkspace(string root, string name, out Workspace workspace)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        using var vault = MobileVaultGuard.Create(directory, VaultCredential.Master(HeaderPassword));
        PortableCredentials.Create(directory, vault);
        var store = new WorkspaceStore(directory, vault);
        workspace = new Workspace();
        workspace.Groups.Add(new ServerGroup(Guid.NewGuid(), "备份分组"));
        workspace.Servers.Add(new ServerProfile(Guid.NewGuid(), "backup-ssh", "192.0.2.77", 22, "root", workspace.Groups[0].Id));
        workspace.Servers.Add(new ServerProfile(Guid.NewGuid(), "backup-rdp", "192.0.2.78", 3389, "demo",
            Protocol: ProtocolKind.Rdp, RdpDisplay: new RdpDisplaySettings(1920, 1080, false)));
        store.Save(workspace);
        return directory;
    }

    private static string ExportBackup(string sourceDirectory, string targetPath, int servers, int groups)
    {
        WorkspaceBackup.Export(sourceDirectory, targetPath, BackupPassword, new BackupSummary(servers, groups, 0, 0));
        return targetPath;
    }

    /// <summary>目标端：一个可解锁的旧工作区（用于验证「导入失败/回滚不毁当前 Data」）。</summary>
    private static string CreateTargetWorkspace(string root, out Workspace workspace)
    {
        var layout = new WorkspaceLayout(root);
        Directory.CreateDirectory(layout.Data);
        using var vault = MobileVaultGuard.Create(layout.Data, VaultCredential.Master("old-master-pw"));
        PortableCredentials.Create(layout.Data, vault);
        var store = new WorkspaceStore(layout.Data, vault);
        workspace = new Workspace();
        workspace.Servers.Add(new ServerProfile(Guid.NewGuid(), "old-connection", "192.0.2.10", 22, "old"));
        store.Save(workspace);
        return layout.Data;
    }

    private static WorkspaceRestoreService Service(string root, IWorkspaceFileSystem? fs = null)
    {
        var layout = new WorkspaceLayout(root);
        return new WorkspaceRestoreService(layout, fs ?? new SystemWorkspaceFileSystem(), new TempStaging(Path.Combine(root, "staging")));
    }

    // ── 用例 ──────────────────────────────────────────────────────────────────

    private static void PreviewReportsSummary()
    {
        string root = Harness.Temp("preview");
        try
        {
            var source = CreateSourceWorkspace(root, "source", out var workspace);
            var backup = ExportBackup(source, Path.Combine(root, "snapshot.apexbak"), workspace.Servers.Count, workspace.Groups.Count);
            var service = Service(Path.Combine(root, "target"));

            var preview = service.PreviewAsync(new LocalFileSource(backup), BackupPassword, CancellationToken.None)
                .GetAwaiter().GetResult();
            Harness.Equal(2, preview.Summary.Servers, "预览应报告连接数（来自 BackupSummary，不解密 connections.apx）");
            Harness.Equal(1, preview.Summary.Groups, "预览应报告分组数");
            Harness.Check(preview.ProtectedWorkspace, "APXKEY01 备份应标记为需要原主密码");
            Harness.Check(preview.Created > DateTimeOffset.UtcNow.AddMinutes(-5), "备份时间应接近当前时间");
            service.Cancel();
            Harness.Pass("Restore.PreviewReportsSummary");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void PreviewRejectsWrongPassword()
    {
        string root = Harness.Temp("preview-bad");
        try
        {
            var source = CreateSourceWorkspace(root, "source", out var workspace);
            var backup = ExportBackup(source, Path.Combine(root, "snapshot.apexbak"), workspace.Servers.Count, workspace.Groups.Count);
            var service = Service(Path.Combine(root, "target"));

            Harness.Throws<System.Security.Cryptography.CryptographicException>(
                () => service.PreviewAsync(new LocalFileSource(backup), "wrong-password", CancellationToken.None)
                    .GetAwaiter().GetResult(),
                "错误的备份密码应抛 CryptographicException（与桌面 Dialogs.Backup.cs:100 同类型）");
            Harness.Check(service.Preview is null, "失败后不应留下预览状态");
            Harness.Pass("Restore.PreviewRejectsWrongPassword");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void ImportInstallsAndParksOldData()
    {
        string root = Harness.Temp("import-ok");
        try
        {
            var source = CreateSourceWorkspace(root, "source", out var backupWorkspace);
            var backupPath = ExportBackup(source, Path.Combine(root, "snapshot.apexbak"),
                backupWorkspace.Servers.Count, backupWorkspace.Groups.Count);

            var targetRoot = Path.Combine(root, "target");
            var targetData = CreateTargetWorkspace(targetRoot, out _);
            string oldFingerprint = Harness.Fingerprint(targetData);

            var service = Service(targetRoot);
            service.PreviewAsync(new LocalFileSource(backupPath), BackupPassword, CancellationToken.None).GetAwaiter().GetResult();
            var result = service.ImportAsync(new RestoreRequest(BackupPassword, HeaderPassword, null), CancellationToken.None)
                .GetAwaiter().GetResult();

            Harness.Equal(RestoreOutcome.Installed, result.Outcome, "导入应成功");
            Harness.Check(result.ParkedPath is not null, "应保留旧工作区目录");
            Harness.Check(Directory.Exists(result.ParkedPath!), "旧工作区目录必须真的存在（可回退）");
            Harness.Equal(oldFingerprint, Harness.Fingerprint(result.ParkedPath!), "旧工作区内容必须原样保留");

            var layout = new WorkspaceLayout(targetRoot);
            Harness.Check(!Directory.Exists(layout.JournalPath) && !File.Exists(layout.JournalPath), "成功导入后应删除事务标记");
            Harness.Check(Directory.EnumerateDirectories(targetRoot, ".incoming-*").Any() == false, "不得残留 .incoming-*");

            // 新 Data 必须能用「备份的原主密码」打开，且内容等于备份
            using var vault = MobileVaultGuard.Open(layout.Data, VaultCredential.Master(HeaderPassword));
            var loaded = new WorkspaceStore(layout.Data, vault).Load();
            Harness.Equal(2, loaded.Servers.Count, "新工作区应包含备份里的连接");
            Harness.Check(loaded.Servers.Any(s => s.Protocol == ProtocolKind.Rdp), "RDP 配置应随备份恢复");
            Harness.Pass("Restore.ImportInstallsAndParksOldData");
        }
        finally { Harness.Cleanup(root); }
    }

    /// <summary>桌面「未设主密码」的备份：header 是 APXOPEN1，导入时必须用新主密码归一化。</summary>
    private static void ImportNormalizesUnprotectedArchive()
    {
        string root = Harness.Temp("import-open");
        try
        {
            var source = Path.Combine(root, "source");
            Directory.CreateDirectory(source);
            // 桌面 PortableWorkspace 允许 password == null → APXOPEN1（PortableVault.Create 的既有行为）。
            using (var openVault = PortableVault.Create(source, null))
            {
                PortableCredentials.Create(source, openVault);
                var store = new WorkspaceStore(source, openVault);
                var workspace = new Workspace();
                workspace.Servers.Add(new ServerProfile(Guid.NewGuid(), "open-ssh", "192.0.2.90", 22, "root"));
                store.Save(workspace);
                WorkspaceBackup.Export(source, Path.Combine(root, "open.apexbak"), BackupPassword, new BackupSummary(1, 0, 0, 0));
            }

            var targetRoot = Path.Combine(root, "target");
            CreateTargetWorkspace(targetRoot, out _);

            var service = Service(targetRoot);
            var preview = service.PreviewAsync(new LocalFileSource(Path.Combine(root, "open.apexbak")), BackupPassword, CancellationToken.None)
                .GetAwaiter().GetResult();
            Harness.Check(!preview.ProtectedWorkspace, "APXOPEN1 备份应报告为「未受主密码保护」");

            // 不给新主密码 → 必须拒绝（不能造出一个移动端打不开的工作区）
            var rejected = service.ImportAsync(new RestoreRequest(BackupPassword, null, null), CancellationToken.None)
                .GetAwaiter().GetResult();
            Harness.Equal(RestoreOutcome.Failed, rejected.Outcome, "缺少新主密码时必须拒绝导入");

            var result = service.ImportAsync(new RestoreRequest(BackupPassword, null, "new-master-pw"), CancellationToken.None)
                .GetAwaiter().GetResult();
            Harness.Equal(RestoreOutcome.Installed, result.Outcome, "设置新主密码后应能导入");

            var layout = new WorkspaceLayout(targetRoot);
            Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(layout.Data),
                "导入后 header 必须升级为 APXKEY01（§3.4）");
            using var vault = MobileVaultGuard.Open(layout.Data, VaultCredential.Master("new-master-pw"));
            Harness.Equal(1, new WorkspaceStore(layout.Data, vault).Load().Servers.Count, "数据应可用");
            Harness.Pass("Restore.ImportNormalizesUnprotectedArchive");
        }
        finally { Harness.Cleanup(root); }
    }

    /// <summary>故障注入：第二次 Move（incoming → Data）抛 → 必须回滚，且旧 Data 字节不变。</summary>
    private static void ImportRollsBackWhenSecondMoveFails()
    {
        string root = Harness.Temp("import-rollback");
        try
        {
            var source = CreateSourceWorkspace(root, "source", out var backupWorkspace);
            var backupPath = ExportBackup(source, Path.Combine(root, "snapshot.apexbak"),
                backupWorkspace.Servers.Count, backupWorkspace.Groups.Count);

            var targetRoot = Path.Combine(root, "target");
            var targetData = CreateTargetWorkspace(targetRoot, out _);
            string oldFingerprint = Harness.Fingerprint(targetData);

            var fs = new FaultyFileSystem(new SystemWorkspaceFileSystem(), failMoveAt: 2);
            var service = Service(targetRoot, fs);
            service.PreviewAsync(new LocalFileSource(backupPath), BackupPassword, CancellationToken.None).GetAwaiter().GetResult();
            var result = service.ImportAsync(new RestoreRequest(BackupPassword, HeaderPassword, null), CancellationToken.None)
                .GetAwaiter().GetResult();

            Harness.Equal(RestoreOutcome.RolledBack, result.Outcome, "第二次移动失败必须回滚");
            Harness.Check(Directory.Exists(targetData), "旧 Data 必须回到原位");
            Harness.Equal(oldFingerprint, Harness.Fingerprint(targetData), "旧 Data 内容必须一字未改");
            Harness.Check(Directory.EnumerateDirectories(targetRoot, ".incoming-*").Any() == false, "回滚后应清理 incoming");
            Harness.Check(!File.Exists(new WorkspaceLayout(targetRoot).JournalPath), "回滚成功后应清理标记");

            // 旧 Data 仍可解锁（证明不是「结构对、密钥坏」）
            using var vault = MobileVaultGuard.Open(targetData, VaultCredential.Master("old-master-pw"));
            Harness.Equal(1, new WorkspaceStore(targetData, vault).Load().Servers.Count, "旧工作区应仍可打开");
            Harness.Pass("Restore.ImportRollsBackWhenSecondMoveFails");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void ImportKeepsDataWhenBackupIsCorrupt()
    {
        string root = Harness.Temp("import-corrupt");
        try
        {
            var source = CreateSourceWorkspace(root, "source", out var backupWorkspace);
            var backupPath = ExportBackup(source, Path.Combine(root, "snapshot.apexbak"),
                backupWorkspace.Servers.Count, backupWorkspace.Groups.Count);
            // 截断到 20 字节：小于 WorkspaceBackup.Open 的最小长度（magic 8 + salt 16 + 28 = 52）→ InvalidDataException
            var bytes = File.ReadAllBytes(backupPath);
            File.WriteAllBytes(backupPath, bytes[..20]);

            var targetRoot = Path.Combine(root, "target");
            var targetData = CreateTargetWorkspace(targetRoot, out _);
            string oldFingerprint = Harness.Fingerprint(targetData);

            var service = Service(targetRoot);
            Harness.Throws<InvalidDataException>(
                () => service.PreviewAsync(new LocalFileSource(backupPath), BackupPassword, CancellationToken.None)
                    .GetAwaiter().GetResult(),
                "损坏的备份必须在预览阶段就被拒绝");

            Harness.Check(Directory.Exists(targetData), "Data 不得被删除");
            Harness.Equal(oldFingerprint, Harness.Fingerprint(targetData), "Data 内容不得被修改");
            Harness.Check(Directory.EnumerateDirectories(targetRoot, ".incoming-*").Any() == false, "失败后不得残留 incoming");
            Harness.Pass("Restore.ImportKeepsDataWhenBackupIsCorrupt");
        }
        finally { Harness.Cleanup(root); }
    }

    /// <summary>模拟「Move(Data→parked) 之后崩溃」：手工造标记与目录，然后验证冷启动回滚。</summary>
    private static void RecoverRollsBackAfterCrashBetweenMoves()
    {
        string root = Harness.Temp("recover-rollback");
        try
        {
            var fs = new SystemWorkspaceFileSystem();
            var layout = new WorkspaceLayout(root);
            CreateTargetWorkspace(root, out _);
            string oldFingerprint = Harness.Fingerprint(layout.Data);

            string parked = layout.NewParked(DateTimeOffset.UtcNow);
            string incoming = layout.NewIncoming();
            fs.MoveDirectory(layout.Data, parked);       // 模拟：旧 Data 已改名
            fs.CreateDirectory(incoming);                // 模拟：新数据只解包了一半
            RestoreJournal.Write(fs, layout.JournalPath,
                new RestoreJournalEntry(RestoreJournal.Version, RestorePhase.Installing, incoming, parked,
                    DateTimeOffset.UtcNow, "snapshot.apexbak"));

            var recovery = RestoreJournal.Recover(fs, layout);
            Harness.Equal(RecoveryOutcome.RolledBack, recovery.Outcome, "应判定为回滚");
            Harness.Check(Directory.Exists(layout.Data), "Data 应恢复");
            Harness.Equal(oldFingerprint, Harness.Fingerprint(layout.Data), "回滚后 Data 应一字未改");
            Harness.Check(!File.Exists(layout.JournalPath), "回滚后应清标记");
            Harness.Check(!Directory.Exists(incoming), "回滚后应删除 incoming");

            using var vault = MobileVaultGuard.Open(layout.Data, VaultCredential.Master("old-master-pw"));
            Harness.Equal(1, new WorkspaceStore(layout.Data, vault).Load().Servers.Count, "回滚后应能正常解锁");
            Harness.Pass("Restore.RecoverRollsBackAfterCrashBetweenMoves");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void RecoverKeepsNewDataAfterInstall()
    {
        string root = Harness.Temp("recover-forward");
        try
        {
            var fs = new SystemWorkspaceFileSystem();
            var layout = new WorkspaceLayout(root);
            CreateTargetWorkspace(root, out _);
            string parked = layout.NewParked(DateTimeOffset.UtcNow);
            fs.MoveDirectory(layout.Data, parked);
            // 新数据已就位（这里直接造一个占位目录，只验证「不误删新 Data」）
            fs.CreateDirectory(layout.Data);
            File.WriteAllText(Path.Combine(layout.Data, "workspace.key"), "new-key");
            RestoreJournal.Write(fs, layout.JournalPath,
                new RestoreJournalEntry(RestoreJournal.Version, RestorePhase.Installing, null, parked,
                    DateTimeOffset.UtcNow, "snapshot.apexbak"));

            var recovery = RestoreJournal.Recover(fs, layout);
            Harness.Equal(RecoveryOutcome.CleanedUp, recovery.Outcome, "Data 已就位时应保持新数据");
            Harness.Check(File.Exists(Path.Combine(layout.Data, "workspace.key")), "新 Data 不得被回滚覆盖");
            Harness.Check(Directory.Exists(parked), "parked 应保留供回退");
            Harness.Check(!File.Exists(layout.JournalPath), "应清标记");
            Harness.Pass("Restore.RecoverKeepsNewDataAfterInstall");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void RollbackRestoresPreviousWorkspace()
    {
        string root = Harness.Temp("rollback-installed");
        try
        {
            var source = CreateSourceWorkspace(root, "source", out var backupWorkspace);
            var backupPath = ExportBackup(source, Path.Combine(root, "snapshot.apexbak"),
                backupWorkspace.Servers.Count, backupWorkspace.Groups.Count);
            var targetRoot = Path.Combine(root, "target");
            var targetData = CreateTargetWorkspace(targetRoot, out _);
            string oldFingerprint = Harness.Fingerprint(targetData);

            var service = Service(targetRoot);
            service.PreviewAsync(new LocalFileSource(backupPath), BackupPassword, CancellationToken.None).GetAwaiter().GetResult();
            var installed = service.ImportAsync(new RestoreRequest(BackupPassword, HeaderPassword, null), CancellationToken.None)
                .GetAwaiter().GetResult();
            Harness.Equal(RestoreOutcome.Installed, installed.Outcome, "前置导入应成功");

            var rolledBack = service.RollbackInstalled(installed.ParkedPath!);
            Harness.Equal(RestoreOutcome.Installed, rolledBack.Outcome, "回退应成功");
            Harness.Equal(oldFingerprint, Harness.Fingerprint(targetData), "回退后 Data 应等于导入前的旧工作区");
            Harness.Check(rolledBack.ParkedPath is not null && Directory.Exists(rolledBack.ParkedPath),
                "被替换下来的新工作区应保留在 .failed-*（供诊断）");

            using var vault = MobileVaultGuard.Open(targetData, VaultCredential.Master("old-master-pw"));
            Harness.Equal(1, new WorkspaceStore(targetData, vault).Load().Servers.Count, "回退后应能用旧主密码解锁");
            Harness.Pass("Restore.RollbackRestoresPreviousWorkspace");
        }
        finally { Harness.Cleanup(root); }
    }

    /// <summary>
    /// 评审阻断项 3 的可执行断言：首次创建设备密钥模式时，若 Keychain/Keystore 写入失败，
    /// 必须把刚建好的 Data 回滚删除，不能留下「用一把没人知道的设备密钥包裹」的死目录。
    /// </summary>
    private static void SetupRollsBackWhenKeystoreFails()
    {
        string root = Harness.Temp("setup-rollback");
        try
        {
            var layout = new WorkspaceLayout(root);
            var fs = new SystemWorkspaceFileSystem();
            var protector = new FailingKeyProtector(failOnSave: true);
            var gate = new WorkspaceGateService(layout, fs, new VaultService(root, protector, null), protector);

            Harness.Throws<IOException>(
                () => gate.SetupAsync(masterPassword: null, CancellationToken.None).GetAwaiter().GetResult(),
                "设备密钥写入失败必须抛 IOException（不能返回一个打不开的 Ready）");

            Harness.Check(!fs.DirectoryExists(layout.Data), "失败后必须删除刚建好的 Data（否则是死目录）");
            Harness.Check(!File.Exists(layout.JournalPath), "失败后不得留下事务标记");
            Harness.Equal(VaultHeaderKind.Missing, VaultHeaderInspector.Inspect(layout.Data),
                "目录已删干净 → header 状态应为 Missing");

            // 重试路径：第二次（存储正常）应能正常创建
            var healthy = new HealthyKeyProtector();
            var gate2 = new WorkspaceGateService(layout, fs, new VaultService(root, healthy, null), healthy);
            var created = gate2.SetupAsync(null, CancellationToken.None).GetAwaiter().GetResult();
            try
            {
                Harness.Equal(GateState.Ready, created.State, "回滚后应能重新创建成功");
                Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(layout.Data), "新 header 必须是 APXKEY01");
            }
            finally { created.Session?.Dispose(); }

            Harness.Pass("Restore.SetupRollsBackWhenKeystoreFails");
        }
        finally { Harness.Cleanup(root); }
    }
}
