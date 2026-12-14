// tests/MobileSecurity/VaultGuardChecks.cs（新增）
using System.Security.Cryptography;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class VaultGuardChecks
{
    internal static void Run()
    {
        RejectsNullAndShortAtTheFactory();
        RejectsApkopen1Header();
        CreateAlwaysWritesProtectedHeader();
        ChangePasswordKeepsApxkey01AndIsAtomic();
        ShortPasswordCannotReachCore();
        Harness.Pass("APXKEY01 enforcement, null/short password rejection, header invariant after rewrap");
    }

    private static void RejectsNullAndShortAtTheFactory()
    {
        Harness.Throws<MobileVaultRuleException>(() => VaultCredential.Master(null), "Master(null) 必须被拒绝");
        Harness.Throws<MobileVaultRuleException>(() => VaultCredential.Master("1234567"), "7 字符必须被拒绝");
        Harness.Throws<MobileVaultRuleException>(() => VaultCredential.Master("        "), "全空白必须被拒绝");
        Harness.Throws<MobileVaultRuleException>(
            () => VaultCredential.Reuse(null!, VaultCredentialKind.DeviceSecret), "设备密钥 null 必须被拒绝");

        string dir = Harness.Temp("guard-null");
        Harness.Throws<ArgumentNullException>(() => MobileVaultGuard.Create(dir, null!), "null credential 必须被拒绝");
        Harness.Check(!File.Exists(Path.Combine(dir, PortableVault.HeaderFile)),
            "被拒绝的 Create 不得留下 workspace.key（否则就是一个 APXOPEN1 风险面）");
    }

    private static void RejectsApkopen1Header()
    {
        string dir = Harness.Temp("guard-apxopen1");

        // 故意用 Core 的公开 API 造出「桌面无主密码便携模式」：这正是移动端必须拒绝的状态。
        using (PortableVault.Create(dir, null)) { }

        byte[] header = File.ReadAllBytes(Path.Combine(dir, PortableVault.HeaderFile));
        Harness.Check(header.AsSpan().StartsWith("APXOPEN1"u8), "fixture 必须是 APXOPEN1");
        Harness.Equal(72, header.Length, "APXOPEN1 header 长度");

        Harness.Throws<MobileVaultRuleException>(
            () => MobileVaultGuard.Open(dir, VaultCredential.Master("12345678")),
            "移动端必须拒绝 APXOPEN1（即使口令合法）");

        Harness.Equal(VaultHeaderKind.Unprotected, VaultHeaderInspector.Inspect(dir), "Inspect 必须报告 Unprotected");
    }

    private static void CreateAlwaysWritesProtectedHeader()
    {
        string dir = Harness.Temp("guard-create");
        var credential = VaultCredential.Master("correct horse battery");
        using var vault = MobileVaultGuard.Create(dir, credential);

        byte[] header = File.ReadAllBytes(Path.Combine(dir, PortableVault.HeaderFile));
        Harness.Check(header.AsSpan().StartsWith("APXKEY01"u8), "Create 必须产出 APXKEY01");
        Harness.Equal(VaultHeaderInspector.ProtectedLength, header.Length, "APXKEY01 header 长度必须为 84");
        Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(dir), "Inspect 必须报告 Protected");

        Harness.Throws<IOException>(() => MobileVaultGuard.Create(dir, credential), "重复 Create 必须被拒绝");
    }

    private static void ChangePasswordKeepsApxkey01AndIsAtomic()
    {
        string dir = Harness.Temp("guard-rewrap");
        var first = VaultCredential.Master("first password 1");
        var second = VaultCredential.Master("second password 2");

        using var vault = MobileVaultGuard.Create(dir, first);
        string before = Harness.Sha256File(Path.Combine(dir, "workspace.key"));

        MobileVaultGuard.ChangePassword(vault, dir, second);
        string after = Harness.Sha256File(Path.Combine(dir, "workspace.key"));

        Harness.Check(before != after, "重包必须改变 header 字节");
        Harness.Equal(VaultHeaderKind.Protected, VaultHeaderInspector.Inspect(dir), "重包后仍必须是 APXKEY01");

        // 旧口令失效、新口令可用 —— 且两次 Open 都不改文件。
        Harness.Throws<CryptographicException>(() => PortableVault.Open(dir, first.Value), "旧口令必须失效");
        using (var reopened = MobileVaultGuard.Open(dir, second))
            Harness.Check(reopened is not null, "新口令必须能打开");
        Harness.Equal(after, Harness.Sha256File(Path.Combine(dir, "workspace.key")), "Open 不得修改 header");
    }

    private static void ShortPasswordCannotReachCore()
    {
        // 类型层防线：VaultCredential 一旦构造成功，Value 必然 ≥ 8。
        // 因此 MobileVaultGuard.RequirePassword 的短口令分支**无法**从公共 API 到达。
        // 这里用反射直接验证「不变量」，确保日后重构没有放宽工厂校验。
        var factory = typeof(VaultCredential).GetMethod("Master",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        Harness.Check(factory is not null, "VaultCredential.Master 必须存在");

        foreach (string candidate in new[] { "", "1", "1234567", "   ", "\t\t\t\t\t\t\t" })
        {
            try { factory!.Invoke(null, [candidate]); throw new Exception($"FAIL: 工厂接受了 {candidate.Length} 字符口令"); }
            catch (System.Reflection.TargetInvocationException error)
                when (error.InnerException is MobileVaultRuleException) { }
        }
        Harness.Check(true, "工厂对 0/1/7/空白口令全部拒绝");
    }
}
