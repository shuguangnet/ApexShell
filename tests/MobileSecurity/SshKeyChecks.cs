// tests/MobileSecurity/SshKeyChecks.cs（新增）
using System.Security.Cryptography;
using System.Text;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class SshKeyChecks
{
    private const string FixtureName = "encrypted-ed25519.openssh";
    private const string FixturePassphrase = "t3-fixture-passphrase";

    internal static async Task RunAsync()
    {
        await ImportsPasswordlessKeyAsync();
        await RejectsPublicKeyAndOversizeAsync();
        await ZeroesImportedBytesAsync();
        await StoresPassphraseEncryptedAsync();
        await EncryptedFixtureRequiresPassphraseAsync();
        await InspectorMatchesPathVariantAsync();
        await DeleteRemovesEntryAsync();
        Harness.Pass("ssh keys: import/open/delete, passphrase protection, 1MB cap, byte zeroing");
    }

    private static async Task<(VaultSession Session, SshKeyImportService Service)> PrepareAsync(string tag)
    {
        string root = Harness.Temp(tag);
        var session = await WorkspaceBootstrap.CreateAsync(Path.Combine(root, "Data"),
            VaultCredential.Device(DeviceSecret.Generate()));
        return (session, new SshKeyImportService(session.Composition.KeyLibrary));
    }

    private static byte[] NewRsaPem()
    {
        using var rsa = RSA.Create(2048);
        return Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem());
    }

    private static async Task ImportsPasswordlessKeyAsync()
    {
        var (session, service) = await PrepareAsync("key-import");
        using (session)
        {
            byte[] pem = NewRsaPem();
            var result = await service.ImportAsync("demo", pem, null, CancellationToken.None);

            Harness.Equal(KeyImportStatus.Imported, result.Status, "未加密 PEM 必须导入成功");
            Harness.Check(result.Info is not null, "必须返回 SshKeyInfo");
            Harness.Equal("RSA", result.Info!.Type, "类型必须是 RSA");
            Harness.Check(result.Info.Bits >= 2048, "位数必须 ≥ 2048");

            using var key = session.Composition.KeyLibrary.Open(result.Info.Id);
            Harness.Check(key is not null, "Open 必须能解析");
            Harness.Equal(1, session.Composition.KeyLibrary.Entries.Count, "Entries 必须只有一条");
        }
    }

    private static async Task RejectsPublicKeyAndOversizeAsync()
    {
        var (session, service) = await PrepareAsync("key-reject");
        using (session)
        {
            byte[] pub = Encoding.ASCII.GetBytes("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----\n");
            var publicResult = await service.ImportAsync("pub", pub, null, CancellationToken.None);
            Harness.Equal(KeyImportStatus.Rejected, publicResult.Status, "公钥必须被拒绝");
            Harness.Check(publicResult.Message!.Contains("公钥"), "错误文案必须点明公钥");
            Harness.Equal(0, session.Composition.KeyLibrary.Entries.Count, "拒绝后不得有条目");

            byte[] huge = new byte[MobileKeyInspector.MaxBytes + 1];
            var hugeResult = await service.ImportAsync("huge", huge, null, CancellationToken.None);
            Harness.Equal(KeyImportStatus.Rejected, hugeResult.Status, "超 1 MB 必须被拒绝");

            byte[] empty = [];
            var emptyResult = await service.ImportAsync("empty", empty, null, CancellationToken.None);
            Harness.Equal(KeyImportStatus.Rejected, emptyResult.Status, "空文件必须被拒绝");
        }
    }

    private static async Task ZeroesImportedBytesAsync()
    {
        var (session, service) = await PrepareAsync("key-zero");
        using (session)
        {
            byte[] pem = NewRsaPem();
            byte[] snapshot = (byte[])pem.Clone();
            Harness.Check(pem.AsSpan().SequenceEqual(snapshot), "前置条件：入参非零");

            await service.ImportAsync("zeroed", pem, null, CancellationToken.None);

            Harness.Check(pem.All(b => b == 0), "Import 返回后入参必须被清零（事实 F3）");
        }
    }

    private static async Task StoresPassphraseEncryptedAsync()
    {
        var (session, service) = await PrepareAsync("key-encrypted");
        using (session)
        {
            byte[] pem = NewRsaPem();
            var result = await service.ImportAsync("with-pass", pem, "top-secret-passphrase", CancellationToken.None);
            Harness.Equal(KeyImportStatus.Imported, result.Status, "带口令导入必须成功");

            byte[] file = await File.ReadAllBytesAsync(Path.Combine(session.DirectoryPath, "ssh-keys.apx"));
            Harness.Check(file.AsSpan().IndexOf("top-secret-passphrase"u8) < 0,
                "ssh-keys.apx 中不得出现口令明文（AAD 绑定的 AES-GCM 已加密）");
            Harness.Check(file.AsSpan().IndexOf("PRIVATE KEY"u8) < 0,
                "ssh-keys.apx 中不得出现 PEM 明文");
        }
    }

    private static async Task EncryptedFixtureRequiresPassphraseAsync()
    {
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", FixtureName);
        if (!File.Exists(fixture))
        {
            Console.WriteLine($"SKIP encrypted fixture missing: {fixture}");
            return;
        }

        var (session, service) = await PrepareAsync("key-fixture");
        using (session)
        {
            byte[] bytes = await File.ReadAllBytesAsync(fixture);

            var missing = await service.ImportAsync("locked", (byte[])bytes.Clone(), null, CancellationToken.None);
            Harness.Equal(KeyImportStatus.NeedsPassphrase, missing.Status, "加密私钥缺口令必须返回 NeedsPassphrase");

            var wrong = await service.ImportAsync("locked", (byte[])bytes.Clone(), "wrong", CancellationToken.None);
            Harness.Equal(KeyImportStatus.NeedsPassphrase, wrong.Status, "错误口令必须返回 NeedsPassphrase");

            var good = await service.ImportAsync("locked", (byte[])bytes.Clone(), FixturePassphrase, CancellationToken.None);
            Harness.Equal(KeyImportStatus.Imported, good.Status, "正确口令必须导入成功");
            using var key = session.Composition.KeyLibrary.Open(good.Info!.Id);
            Harness.Check(key is not null, "加密私钥必须能解析");
        }
    }

    private static async Task InspectorMatchesPathVariantAsync()
    {
        // 同一份内容，路径版（Core）与字节版（移动）结论必须一致。
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", FixtureName);
        if (!File.Exists(fixture))
        {
            Console.WriteLine($"SKIP encrypted fixture missing: {fixture}");
            return;
        }

        string dir = Harness.Temp("key-inspector");
        string locked = Path.Combine(dir, "key.locked");
        string plain = Path.Combine(dir, "plain.pem");
        // System.IO.File 没有 CopyAsync（.NET BCL 未提供）；这是测试里的同步小文件复制。
        File.Copy(fixture, locked);
        await File.WriteAllBytesAsync(plain, NewRsaPem());

        // 加密样本：两条路径都必须判定为「需要口令」。
        Harness.Equal(true, SshKeyFile.RequiresPassphrase(locked), "Core 路径版：加密私钥需要口令");
        Harness.Equal(true, MobileKeyInspector.RequiresPassphrase(await File.ReadAllBytesAsync(locked)),
            "移动字节版：加密私钥需要口令");

        // 未加密样本：两条路径都必须判定为「不需要口令」。
        Harness.Equal(false, SshKeyFile.RequiresPassphrase(plain), "Core 路径版：明文私钥不需要口令");
        Harness.Equal(false, MobileKeyInspector.RequiresPassphrase(await File.ReadAllBytesAsync(plain)),
            "移动字节版：明文私钥不需要口令");

        // 无法识别的垃圾：两边都必须抛 IOException（同一类错误，文案同源）。
        string junk = Path.Combine(dir, "junk.bin");
        await File.WriteAllBytesAsync(junk, [1, 2, 3, 4, 5, 6, 7, 8]);
        Harness.Throws<IOException>(() => SshKeyFile.RequiresPassphrase(junk), "Core 路径版：垃圾输入必须拒绝");

        // 注意：lambda 里不能 await（会编译失败），先把字节取出来。
        byte[] junkBytes = await File.ReadAllBytesAsync(junk);
        Harness.Throws<IOException>(
            () => MobileKeyInspector.RequiresPassphrase(junkBytes), "移动字节版：垃圾输入必须拒绝");
    }

    private static async Task DeleteRemovesEntryAsync()
    {
        var (session, service) = await PrepareAsync("key-delete");
        using (session)
        {
            var imported = await service.ImportAsync("gone", NewRsaPem(), null, CancellationToken.None);
            Guid id = imported.Info!.Id;
            Harness.Check(service.IsAvailable(id), "导入后必须可用");

            service.Delete(id);
            Harness.Check(!service.IsAvailable(id), "删除后必须不可用");
            Harness.Equal(0, session.Composition.KeyLibrary.Entries.Count, "Entries 必须为空");
        }
    }
}
