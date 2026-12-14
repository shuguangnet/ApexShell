// src/MobileSecurity/Vault/WorkspaceBootstrap.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 首次创建工作区。与桌面 <c>PortableWorkspace.Create</c>（src/App/PortableWorkspace.cs:37）
/// 同构：先在**同父目录**的 staging 里建全部文件，再把整个目录 Move 过去。
/// <para>
/// 为什么必须 staging：<c>PortableVault.Create</c> / <c>WorkspaceStore.Save</c> /
/// <c>PortableCredentials.Create</c> 是三次独立写盘（没有事务）。中途失败会在目标目录
/// 留下半个工作区，而 <c>WorkspaceStore.Load()</c> 对「缺 ssh-credentials.apx」会抛
/// 「便携目录中缺少 SSH 凭据文件」。staging + Move 让失败可整体丢弃。
/// </para>
/// </summary>
public static class WorkspaceBootstrap
{
    public sealed record BootstrapResult(VaultSession Session, bool Migrated);

    public static async Task<BootstrapResult> CreateAsync(string directory, VaultCredential credential,
        Workspace? seed = null, IEnumerable<ServerProfile>? migrateCredentialsFrom = null,
        ISshCredentials? legacyCredentials = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(credential);

        directory = Path.GetFullPath(directory);
        if (File.Exists(Path.Combine(directory, PortableVault.HeaderFile)))
            throw new IOException("这个目录已经有工作区，不能重复创建。");

        string parent = Path.GetDirectoryName(directory)
            ?? throw new IOException("工作区目录必须位于某个父目录下。");
        string staging = Path.Combine(parent, ".apex-mobile-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        PortableVault? vault = null;
        try
        {
            vault = await Task.Run(() => MobileVaultGuard.Create(staging, credential), cancellationToken)
                .ConfigureAwait(false);

            var store = new WorkspaceStore(staging, vault);

            // F4：导出与 Load 的前置文件，缺一不可。
            var credentials = PortableCredentials.Create(staging, vault);   // ssh-credentials.apx
            store.Save(seed ?? new Workspace());                            // connections.apx

            // ssh-keys.apx 不预先创建：SshKeyLibrary 的 Read() 对缺失文件返回空列表，
            // 而 WorkspaceBackup.Export 只在 counts.Keys > 0 时才要求它存在（WorkspaceBackup.cs:59）。
            bool migrated = migrateCredentialsFrom is not null && legacyCredentials is not null &&
                credentials.MigrateFrom(legacyCredentials, migrateCredentialsFrom) != 0;

            // staging 与目标同父目录 → WorkspaceStore.PortableRoot 一致，相对 KeyPath 保持有效。
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false);   // 只接受空目录
            Directory.Move(staging, directory);

            var session = new VaultSession(directory, vault, credential, credential);
            vault = null;   // 所有权转移给 session，不能在上面的 finally 里 Dispose
            return new(session, migrated);
        }
        finally
        {
            if (vault is not null) vault.Dispose();
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
            }
        }
    }
}
