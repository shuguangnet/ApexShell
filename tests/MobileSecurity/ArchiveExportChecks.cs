// tests/MobileSecurity/ArchiveExportChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class ArchiveExportChecks
{
    internal static async Task RunAsync()
    {
        await SwitchesToMasterAndBackAsync();
        await ExportFailureRestoresDeviceSecretAsync();
        await DestinationFailureRestoresDeviceSecretAsync();
        await RefusesDeviceSecretAsMasterAsync();
        await RefusesIncompleteWorkspaceAsync();
        Harness.Pass("archive export: master switch + rollback + destination failure + guards");
    }

    private static async Task<(VaultSession Session, PrivateDirectoryStaging Staging, string Dir, DeviceSecret Device)>
        PrepareAsync(string tag)
    {
        string root = Harness.Temp(tag);
        string data = Path.Combine(root, "Data");
        var device = DeviceSecret.Generate();
        var session = await WorkspaceBootstrap.CreateAsync(data, VaultCredential.Device(device));
        var staging = new PrivateDirectoryStaging(Path.Combine(root, "staging"), new FixedSpaceProbe(10L * 1024 * 1024 * 1024));
        return (session, staging, root, device);
    }

    private static async Task SwitchesToMasterAndBackAsync()
    {
        var (session, staging, root, device) = await PrepareAsync("export-ok");
        using (session)
        {
            var service = new WorkspaceArchiveService(session, new CoreArchiveWriter(), staging,
                Path.Combine(root, "pending-key-switch.txt"));
            var target = new FakeDestination();

            var result = await service.ExportAsync(target, "user master password", "backup password 1",
                new BackupSummary(0, 0, 0, 0), CancellationToken.None);

            Harness.Check(result.Succeeded, $"导出必须成功：{result.Error}");
            Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(session.DirectoryPath),
                "导出后 header 必须仍是 APXKEY01");
            Harness.Equal(VaultCredentialKind.DeviceSecret, session.Current.Kind, "导出后会话必须回到设备密钥模式");
            Harness.Check(!File.Exists(Path.Combine(root, "pending-key-switch.txt")), "标记必须被清除");

            // 切回之后：设备密钥可开、主密码不可开。
            using (var reopened = MobileVaultGuard.Open(session.DirectoryPath,
                VaultCredential.Reuse(device.Value, VaultCredentialKind.DeviceSecret)))
                Harness.Check(reopened is not null, "设备密钥必须仍能打开");
            Harness.Throws<System.Security.Cryptography.CryptographicException>(
                () => PortableVault.Open(session.DirectoryPath, "user master password"), "主密码必须已失效");

            // 交付内容必须是可被桌面 Core 打开的 .apexbak，且内部 workspace.key 是主密码包裹。
            target.Buffer.Position = 0;
            string delivered = Path.Combine(root, "delivered.apexbak");
            await File.WriteAllBytesAsync(delivered, target.Buffer.ToArray());
            using var backup = WorkspaceBackup.Open(delivered, "backup password 1");
            Harness.Check(backup.ProtectedWorkspace, "备份内的工作区必须是受保护格式");

            // staging 必须已清理（成功路径）。
            Harness.Equal(0, staging.Measure().Files, "成功交付后 staging 必须为空");
        }
    }

    private static async Task ExportFailureRestoresDeviceSecretAsync()
    {
        var (session, staging, root, _) = await PrepareAsync("export-fail");
        using (session)
        {
            var service = new WorkspaceArchiveService(session, new FaultyArchiveWriter(fail: true), staging,
                Path.Combine(root, "pending-key-switch.txt"));

            var result = await service.ExportAsync(new FakeDestination(), "user master password",
                "backup password 1", new BackupSummary(0, 0, 0, 0), CancellationToken.None);

            Harness.Check(!result.Succeeded, "注入失败必须报告失败");
            Harness.Equal(RollbackOutcome.Restored, result.Rollback, "必须报告已切回设备密钥");
            Harness.Equal(VaultCredentialKind.DeviceSecret, session.Current.Kind, "会话必须回到设备密钥模式");
            Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(session.DirectoryPath),
                "header 必须仍是 APXKEY01");
            Harness.Check(!File.Exists(Path.Combine(root, "pending-key-switch.txt")), "标记必须被清除");
            Harness.Equal(0, staging.Measure().Files, "失败路径也必须清理 staging（finally）");
        }
    }

    private static async Task DestinationFailureRestoresDeviceSecretAsync()
    {
        var (session, staging, root, _) = await PrepareAsync("export-destfail");
        using (session)
        {
            var service = new WorkspaceArchiveService(session, new CoreArchiveWriter(), staging,
                Path.Combine(root, "pending-key-switch.txt"));

            // 导出成功、交付失败：这是最容易被忽略的路径 —— 也必须切回设备密钥。
            var result = await service.ExportAsync(new FakeDestination(failOnOpen: true), "user master password",
                "backup password 1", new BackupSummary(0, 0, 0, 0), CancellationToken.None);

            Harness.Check(!result.Succeeded, "交付失败必须报告失败");
            Harness.Equal(VaultCredentialKind.DeviceSecret, session.Current.Kind, "交付失败也必须切回设备密钥");
            Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(session.DirectoryPath),
                "header 必须仍是 APXKEY01");
            Harness.Equal(0, staging.Measure().Files, "staging 必须被清理");
        }
    }

    private static async Task RefusesDeviceSecretAsMasterAsync()
    {
        var (session, staging, root, device) = await PrepareAsync("export-same");
        using (session)
        {
            var service = new WorkspaceArchiveService(session, new CoreArchiveWriter(), staging,
                Path.Combine(root, "pending-key-switch.txt"));

            var result = await service.ExportAsync(new FakeDestination(), device.Value,
                "backup password 1", new BackupSummary(0, 0, 0, 0), CancellationToken.None);

            Harness.Check(!result.Succeeded, "设备密钥不得作为临时主密码");
            Harness.Equal(RollbackOutcome.NotNeeded, result.Rollback, "未切换时无需回滚");
        }
    }

    private static async Task RefusesIncompleteWorkspaceAsync()
    {
        string root = Harness.Temp("export-incomplete");
        string data = Path.Combine(root, "Data");
        var device = DeviceSecret.Generate();
        var session = await WorkspaceBootstrap.CreateAsync(data, VaultCredential.Device(device));
        using (session)
        {
            File.Delete(Path.Combine(data, "ssh-credentials.apx"));   // 制造 F4 缺失
            var staging = new PrivateDirectoryStaging(Path.Combine(root, "staging"));
            var service = new WorkspaceArchiveService(session, new CoreArchiveWriter(), staging,
                Path.Combine(root, "pending-key-switch.txt"));

            var result = await service.ExportAsync(new FakeDestination(), "user master password",
                "backup password 1", new BackupSummary(0, 0, 0, 0), CancellationToken.None);

            Harness.Check(!result.Succeeded, "缺文件必须提前失败");
            Harness.Check(result.Error!.Contains("ssh-credentials.apx"), "错误必须点明缺哪个文件");
            Harness.Equal(VaultCredentialKind.DeviceSecret, session.Current.Kind, "未切换 → 会话不变");
        }
    }
}
