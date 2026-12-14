// tests/MobileSecurity/VaultSessionChecks.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class VaultSessionChecks
{
    internal static async Task RunAsync()
    {
        await UnlocksWithDeviceSecretAsync();
        await MissingDeviceSecretNeverRebuildsAsync();
        await Apkopen1IsRefusedByServiceAsync();
        await RecoversFromCrashedSwitchAsync();
        Harness.Pass("vault service: device unlock, missing-secret fallback, APXOPEN1 refusal, crashed-switch recovery");
    }

    private static async Task UnlocksWithDeviceSecretAsync()
    {
        string dir = Harness.Temp("vault-ok");
        string data = Path.Combine(dir, "Data");

        var secret = DeviceSecret.Generate();
        using (var created = await WorkspaceBootstrap.CreateAsync(data, VaultCredential.Device(secret)))
        {
            Harness.Check(File.Exists(Path.Combine(data, "workspace.key")), "必须创建 workspace.key");
            Harness.Check(File.Exists(Path.Combine(data, "connections.apx")), "必须创建 connections.apx（F4）");
            Harness.Check(File.Exists(Path.Combine(data, "ssh-credentials.apx")), "必须创建 ssh-credentials.apx（F4）");
        }

        var store = new InMemorySecretStore();
        await new TestKeyProtector(store).SaveAsync(KeyProtectorChecks.Name, secret.Value, CancellationToken.None);

        var service = new VaultService(data, new TestKeyProtector(store),
            Path.Combine(dir, "pending-key-switch.txt"));
        var result = await service.OpenAsync(allowBiometric: false, CancellationToken.None);

        Harness.Equal(UnlockOutcome.Unlocked, result.Outcome, "设备密钥必须能解锁");
        Harness.Check(result.Session is not null, "Unlocked 必须带 session");
        Harness.Equal(VaultCredentialKind.DeviceSecret, result.Session!.Current.Kind, "会话应记录为设备密钥模式");
        result.Session.Dispose();
    }

    private static async Task MissingDeviceSecretNeverRebuildsAsync()
    {
        string dir = Harness.Temp("vault-missing");
        string data = Path.Combine(dir, "Data");

        var secret = DeviceSecret.Generate();
        using (var created = await WorkspaceBootstrap.CreateAsync(data, VaultCredential.Device(secret))) { }

        string before = Harness.Sha256Directory(data);
        var store = new InMemorySecretStore();       // 空：模拟「用户清了应用数据 / 换了设备」

        var service = new VaultService(data, new TestKeyProtector(store),
            Path.Combine(dir, "pending-key-switch.txt"));
        var result = await service.OpenAsync(allowBiometric: false, CancellationToken.None);

        Harness.Equal(UnlockOutcome.NeedsMasterPassword, result.Outcome, "设备密钥缺失必须要求主密码");
        Harness.Check(result.Session is null, "不得返回 session");
        Harness.Equal(before, Harness.Sha256Directory(data), "工作区文件必须逐字节不变（不重建、不覆盖）");
        Harness.Equal(0, store.Writes, "不得写入新的设备密钥");
        Harness.Equal(0, store.Deletes, "不得删除任何条目");
    }

    private static async Task Apkopen1IsRefusedByServiceAsync()
    {
        string dir = Harness.Temp("vault-apxopen1");
        string data = Path.Combine(dir, "Data");
        Directory.CreateDirectory(data);
        using (PortableVault.Create(data, null)) { }
        // 刻意不建 connections.apx / ssh-credentials.apx：本用例只验证「header 分类」，
        // VaultService 在 header 判定阶段就应返回 NeedsRecovery，不会走到 Store.Load()。
        // 若日后实现顺序变化导致本用例变成「缺文件」，这里必须补建两个文件（F4）。

        var service = new VaultService(data, new TestKeyProtector(new InMemorySecretStore()), null);
        var result = await service.OpenAsync(allowBiometric: false, CancellationToken.None);

        Harness.Equal(UnlockOutcome.NeedsRecovery, result.Outcome, "APXOPEN1 必须走 NeedsRecovery");
        Harness.Check(result.Message.Contains("APXOPEN1"), "文案必须点明 APXOPEN1，便于用户理解");
        Harness.Check(result.Session is null, "绝不返回 session");
    }

    private static async Task RecoversFromCrashedSwitchAsync()
    {
        string dir = Harness.Temp("vault-crashed");
        string data = Path.Combine(dir, "Data");
        string marker = Path.Combine(dir, "pending-key-switch.txt");

        var device = DeviceSecret.Generate();
        var master = "user master password";
        using (var created = await WorkspaceBootstrap.CreateAsync(data, VaultCredential.Device(device))) { }

        // 模拟「导出中途被杀」：header 已切到主密码、设备密钥条目丢失、标记还在。
        using (var probe = MobileVaultGuard.Open(data, VaultCredential.Device(device)))
            MobileVaultGuard.ChangePassword(probe, data, VaultCredential.Master(master));
        PendingKeySwitch.Begin(marker, "archive-export");

        var store = new InMemorySecretStore();
        var service = new VaultService(data, new TestKeyProtector(store), marker);

        var first = await service.OpenAsync(allowBiometric: false, CancellationToken.None);
        Harness.Equal(UnlockOutcome.NeedsMasterPassword, first.Outcome, "崩溃后必须要求主密码");
        Harness.Check(first.Message.Contains("上次导出未正常结束"), "文案必须解释原因");

        var second = await service.OpenWithMasterAsync(master, rebindDeviceSecret: true, CancellationToken.None);
        Harness.Equal(UnlockOutcome.Unlocked, second.Outcome, "主密码必须能解锁");
        Harness.Check(second.Session is not null, "必须返回 session");

        // 恢复后：header 回到 APXKEY01、标记清除、新设备密钥可读且可解锁。
        Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(data), "恢复后必须仍是 APXKEY01");
        Harness.Check(!File.Exists(marker), "标记必须被清除");
        Harness.Equal(1, store.Writes, "必须写入一个新的设备密钥（受控重绑定）");

        var rebound = await new TestKeyProtector(store).LoadAsync(KeyProtectorChecks.Name, false, CancellationToken.None);
        Harness.Equal(KeyAccessStatus.Ok, rebound.Status, "重绑定后必须可读");
        using (var reopened = MobileVaultGuard.Open(data, VaultCredential.Reuse(rebound.Secret!, VaultCredentialKind.DeviceSecret)))
            Harness.Check(reopened is not null, "新设备密钥必须能打开工作区");

        // 旧主密码已失效 —— 证明 header 真的被重包了。
        Harness.Throws<System.Security.Cryptography.CryptographicException>(
            () => PortableVault.Open(data, master), "重绑定后主密码必须失效");

        second.Session!.Dispose();
    }
}
