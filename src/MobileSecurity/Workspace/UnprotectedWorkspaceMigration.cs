// src/MobileSecurity/Workspace/UnprotectedWorkspaceMigration.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 把桌面的「无主密码」工作区（<c>APXOPEN1</c>）一次性升级为 <c>APXKEY01</c>。
/// <para>
/// <b>这是 T3 §6.3 A1 断言唯一允许的例外文件</b>，且本文件里只允许出现两处直接调用：
/// <list type="number">
/// <item><c>PortableVault.Open(directory, null)</c>：APXOPEN1 的唯一合法打开方式（Core 用 null 表示「无包裹口令」）。</item>
/// <item><c>vault.ChangePassword(directory, credential.Value)</c>：不能用 <c>MobileVaultGuard.ChangePassword</c>，
///       因为它会先做 <c>RequireProtectedHeader(before)</c>，对 APXOPEN1 必然抛。</item>
/// </list>
/// 两个调用点都必须在同一行尾加 <c>// A1-EXCEPTION</c> 注释，供 §5.2 的 grep 断言精确匹配。
/// </para>
/// <para>
/// 三条前置/后置断言（缺一不可）：
/// <list type="number">
/// <item>进入前 header 必须是 <see cref="VaultHeaderKind.Unprotected"/>（否则抛：防误用为通用入口）；</item>
/// <item>新口令必须是合法的 <see cref="VaultCredential.Master"/>（≥8、非全空白、非 null）；</item>
/// <item>结束后必须 <see cref="MobileVaultGuard.RequireProtectedHeader"/>（防「迁移了但还是明文」）。</item>
/// </list>
/// </para>
/// </summary>
public static class UnprotectedWorkspaceMigration
{
    /// <summary>就地升级（只改 <c>workspace.key</c>，不动任何数据文件）。</summary>
    public static void Protect(string directory, string newMasterPassword)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var credential = VaultCredential.Master(newMasterPassword);   // 抛 MobileVaultRuleException

        if (VaultHeaderInspector.Inspect(directory) != VaultHeaderKind.Unprotected)
            throw new MobileVaultRuleException("该工作区不是 APXOPEN1 格式，拒绝执行明文迁移。");

        using var vault = PortableVault.Open(directory, null);         // A1-EXCEPTION：APXOPEN1 只能这样打开
        vault.ChangePassword(directory, credential.Value);             // A1-EXCEPTION：绕过 Guard 的 before 断言

        MobileVaultGuard.RequireProtectedHeader(directory, "UnprotectedMigration");
    }

    /// <summary>只读探测：这个目录是不是「桌面未设主密码」的工作区。</summary>
    public static bool IsUnprotected(string directory) =>
        VaultHeaderInspector.Inspect(directory) == VaultHeaderKind.Unprotected;
}
