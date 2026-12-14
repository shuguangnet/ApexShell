// src/MobileSecurity/Vault/MobileVaultGuard.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 移动端访问 <see cref="PortableVault"/> 的唯一入口。
/// <para>
/// 目标：**在类型与运行期两层**上让「password == null」与「length &lt; 8」无法到达 Core。
/// 特别地，<c>APXOPEN1</c>（data key 明文写入 workspace.key）不是「不安全选项」，
/// 而是移动端的**禁止状态**：即使它已经存在于磁盘上，本类也拒绝打开（只允许用户用
/// 主密码重新包一次，或从备份恢复）。
/// </para>
/// </summary>
public static class MobileVaultGuard
{
    public static PortableVault Create(string directory, VaultCredential credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(credential);
        RequirePassword(credential.Value, "Create");

        // 二次确认：Create 用 FileMode.CreateNew，已存在会抛；这里提前给出可读错误。
        if (File.Exists(Path.Combine(directory, PortableVault.HeaderFile)))
            throw new IOException("这个目录已经有工作区密钥，不能重复创建。");

        PortableVault vault = PortableVault.Create(directory, credential.Value);
        RequireProtectedHeader(directory, "Create");
        return vault;
    }

    public static PortableVault Open(string directory, VaultCredential credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(credential);

        // 先体检 header：把「未受保护的工作区」挡在口令校验之前，错误文案才准确。
        switch (VaultHeaderInspector.Inspect(directory))
        {
            case VaultHeaderKind.Missing:
                throw new IOException("工作区目录缺少 workspace.key。");
            case VaultHeaderKind.Unprotected:
                throw new MobileVaultRuleException(
                    "该工作区未受口令保护（APXOPEN1，数据密钥以明文保存在 workspace.key 中）。" +
                    "移动端不会打开这种工作区：请先在桌面端启用主密码，或从 .apexbak 恢复。");
            case VaultHeaderKind.Corrupt:
                throw new IOException("workspace.key 已损坏或版本不受支持，请从 .apexbak 恢复。");
        }

        RequirePassword(credential.Value, "Open");
        return PortableVault.Open(directory, credential.Value);
    }

    /// <summary>
    /// 重包 header。**只改 workspace.key，不动任何数据文件**（PortableVault.cs:69 注释为证）。
    /// </summary>
    public static void ChangePassword(PortableVault vault, string directory, VaultCredential replacement)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(replacement);
        RequirePassword(replacement.Value, "ChangePassword");

        RequireProtectedHeader(directory, "ChangePassword(before)");
        vault.ChangePassword(directory, replacement.Value);
        RequireProtectedHeader(directory, "ChangePassword(after)");
    }

    /// <summary>
    /// 兜底断言：workspace.key 必须是 APXKEY01 且长度 84。任何写操作之后都调用一次，
    /// 这样「退化成 APXOPEN1」会在发生的那一行立刻炸，而不是等到下次启动。
    /// </summary>
    public static void RequireProtectedHeader(string directory, string operation)
    {
        var kind = VaultHeaderInspector.Inspect(directory);
        if (kind == VaultHeaderKind.Protected) return;
        throw new MobileVaultRuleException(
            $"{operation} 之后 workspace.key 不是受保护格式（实际：{kind}）。已中止，请从备份恢复。");
    }

    /// <summary>
    /// 口令硬校验。与 <c>PortableVault.BuildHeader</c> 的下限一致，但额外拒绝全空白
    /// （Core 只判长度，因此 "        " 在桌面能通过——移动端不复制这个宽松度）。
    /// </summary>
    private static void RequirePassword(string? value, string operation)
    {
        if (value is null)
            throw new MobileVaultRuleException(
                $"{operation} 拒绝 null 口令：null 会让 PortableVault 写出 APXOPEN1 明文 header。");
        if (value.Length < VaultCredential.MinLength)
            throw new MobileVaultRuleException(
                $"{operation} 拒绝长度 {value.Length} 的口令：至少需要 {VaultCredential.MinLength} 个字符。");
        if (string.IsNullOrWhiteSpace(value))
            throw new MobileVaultRuleException($"{operation} 拒绝全空白口令。");
    }
}
