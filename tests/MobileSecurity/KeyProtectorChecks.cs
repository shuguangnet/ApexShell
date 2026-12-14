// tests/MobileSecurity/KeyProtectorChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class KeyProtectorChecks
{
    internal const string Name = "vault.device-secret";

    internal static async Task RunAsync()
    {
        await MissingNeverWritesAsync();
        await CorruptPayloadIsUnreadableAsync();
        await LoadNeverMutatesStorageAsync();
        await BiometricDeniedIsNotMissingAsync();
        await SaveRejectsWeakSecretsAsync();
        await RoundTripsDeviceSecretAsync();
        Harness.Pass("key protector: missing/unreadable/denied semantics, zero writes on failure, strength gate");
    }

    private static async Task MissingNeverWritesAsync()
    {
        var store = new InMemorySecretStore();
        var protector = new TestKeyProtector(store);

        var result = await protector.LoadAsync(Name, allowBiometric: true, CancellationToken.None);

        Harness.Equal(KeyAccessStatus.Missing, result.Status, "空存储必须返回 Missing");
        Harness.Check(!result.HasSecret, "Missing 不得携带 secret");
        Harness.Equal(0, store.Writes, "Missing 路径不得写入（这就是「不静默重建」的机器断言）");
        Harness.Equal(0, store.Deletes, "Missing 路径不得删除");
    }

    private static async Task CorruptPayloadIsUnreadableAsync()
    {
        foreach (string payload in new[]
        {
            "APXDS1|not-base64!!|x",                    // 非法 base64url
            "APXDS1|AAAA|AAAA",                          // 长度不对
            "APXKEY01|" + new string('A', 43) + "|" + new string('B', 11),   // 前缀错
            "APXDS1|" + new string('A', 43) + "|" + new string('B', 11)      // 校验和不匹配
        })
        {
            var store = new InMemorySecretStore();
            store.Seed("apexshell.v1." + Name, payload);
            var protector = new TestKeyProtector(store);

            var result = await protector.LoadAsync(Name, allowBiometric: false, CancellationToken.None);
            Harness.Equal(KeyAccessStatus.Unreadable, result.Status, $"损坏载荷必须 Unreadable: {payload[..12]}");
            Harness.Equal(0, store.Writes, "Unreadable 路径不得写入");
        }
    }

    private static async Task LoadNeverMutatesStorageAsync()
    {
        var store = new InMemorySecretStore();
        var secret = DeviceSecret.Generate();
        store.Seed("apexshell.v1." + Name, secret.Value);
        var protector = new TestKeyProtector(store);

        var before = string.Join("|", store.Snapshot.Select(p => p.Key + "=" + p.Value));
        var ok = await protector.LoadAsync(Name, allowBiometric: false, CancellationToken.None);
        var after = string.Join("|", store.Snapshot.Select(p => p.Key + "=" + p.Value));

        Harness.Equal(KeyAccessStatus.Ok, ok.Status, "有效载荷必须 Ok");
        Harness.Equal(secret.Value, ok.Secret, "读回的必须与写入一致");
        Harness.Equal(before, after, "Load 不得改变存储内容");
        Harness.Equal(0, store.Writes + store.Deletes, "Load 不得产生写/删");
    }

    private static async Task BiometricDeniedIsNotMissingAsync()
    {
        var store = new InMemorySecretStore();
        store.Seed("apexshell.v1." + Name, DeviceSecret.Generate().Value);

        var denied = new TestKeyProtector(store, new FakeBiometricGate(true, BiometricVerdict.Denied));
        var result = await denied.LoadAsync(Name, allowBiometric: true, CancellationToken.None);
        Harness.Equal(KeyAccessStatus.Denied, result.Status, "用户取消必须是 Denied，不能是 Missing");
        Harness.Equal(0, store.Writes + store.Deletes, "Denied 不得写/删");

        // allowBiometric = false：存在性探测不得弹生物识别。
        var skipped = await denied.LoadAsync(Name, allowBiometric: false, CancellationToken.None);
        Harness.Equal(KeyAccessStatus.Ok, skipped.Status, "allowBiometric=false 必须直接返回密钥");

        // 生物识别不可用：不是失败，继续返回密钥。
        var unavailable = new TestKeyProtector(store, new FakeBiometricGate(false, BiometricVerdict.Denied));
        var fallback = await unavailable.LoadAsync(Name, allowBiometric: true, CancellationToken.None);
        Harness.Equal(KeyAccessStatus.Ok, fallback.Status, "生物识别不可用必须降级为正常读取");
    }

    private static async Task SaveRejectsWeakSecretsAsync()
    {
        var protector = new TestKeyProtector(new InMemorySecretStore());
        await Harness.ThrowsAsync<ArgumentException>(
            () => protector.SaveAsync(Name, "short", CancellationToken.None), "弱设备密钥必须被拒绝");
        await Harness.ThrowsAsync<ArgumentException>(
            () => protector.SaveAsync(Name, new string('x', 200), CancellationToken.None), "非 APXDS1 载荷必须被拒绝");
        await Harness.ThrowsAsync<ArgumentException>(
            () => protector.SaveAsync("bad key with space", DeviceSecret.Generate().Value, CancellationToken.None),
            "非法存储键必须被拒绝");
    }

    private static async Task RoundTripsDeviceSecretAsync()
    {
        var store = new InMemorySecretStore();
        var protector = new TestKeyProtector(store);
        var secret = DeviceSecret.Generate();

        await protector.SaveAsync(Name, secret.Value, CancellationToken.None);
        var loaded = await protector.LoadAsync(Name, allowBiometric: false, CancellationToken.None);

        Harness.Equal(KeyAccessStatus.Ok, loaded.Status, "保存后必须可读");
        Harness.Equal(secret.Value, loaded.Secret, "往返必须一致");
        Harness.Check(DeviceSecret.IsStrong(loaded.Secret), "载荷必须通过强度校验");
        Harness.Check(loaded.Secret!.Length >= 8, "设备密钥长度必须 ≥ 8（PortableVault.BuildHeader 的下限）");
    }
}
