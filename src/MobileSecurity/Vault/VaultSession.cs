// src/MobileSecurity/Vault/VaultSession.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 一次已解锁的工作区会话：data key（<see cref="Vault"/>）+ 当前 header 的包裹口令（<see cref="Current"/>）。
/// <para>
/// <b>为什么每次重包都要新开一个 probe vault</b>：<c>PortableVault.ChangePassword</c> 用
/// <c>headerHash</c> 做并发保护（PortableVault.cs:79–87），而这个 hash 是构造/上一次
/// ChangePassword 时的快照。导出流程会连续改两次 header，若复用同一实例并混入
/// 「异常后重新打开」的路径，很容易命中「工作区密钥文件已更改，请重新打开工作区」。
/// <see cref="ReWrap"/> 每次都用 <c>Open(Current)</c> 得到新鲜快照，改完即 Dispose，
/// 从结构上消除这个时序脆弱点（P3）。
/// </para>
/// </summary>
public sealed class VaultSession : IDisposable
{
    private PortableVault vault;
    private bool disposed;
    private WorkspaceComposition? composition;

    /// <summary>导出流程的「切回目标」。从主密码模式进入时为 null；重绑定后补上。</summary>
    private VaultCredential? deviceCredential;

    internal VaultSession(string directoryPath, PortableVault vault, VaultCredential current,
        VaultCredential? deviceCredential)
    {
        DirectoryPath = directoryPath;
        this.vault = vault;
        Current = current;
        this.deviceCredential = deviceCredential;
    }

    public string DirectoryPath { get; }

    /// <summary>只用于 <c>Protect</c>/<c>Unprotect</c>。不要拿它调 <c>ChangePassword</c>（见类型注释）。</summary>
    public PortableVault Vault => disposed ? throw new ObjectDisposedException(nameof(VaultSession)) : vault;

    /// <summary>当前 <c>workspace.key</c> 的包裹口令。</summary>
    public VaultCredential Current { get; private set; }

    /// <summary>导出流程要切回的设备凭据；主密码模式下为 null。</summary>
    public VaultCredential? DeviceCredentialOrNull() => deviceCredential;

    public VaultCredential DeviceCredentialOrThrow() =>
        deviceCredential ?? throw new MobileVaultRuleException("当前会话没有设备密钥，无法切回免输入模式。");

    /// <summary>
    /// 只更新「当前包裹口令」的记账，不碰文件、不碰 data key。
    /// 仅在外部已用 probe 完成 header 重包且确认成功时调用。
    /// </summary>
    internal void AdoptKeptKey(VaultCredential current) => Current = current;

    /// <summary>受控重绑定成功后，把新的设备凭据记入会话（否则下次导出无法切回）。</summary>
    internal void AdoptDeviceCredential(VaultCredential device) => deviceCredential = device;

    /// <summary>装配组合根（首次访问时创建）。</summary>
    public WorkspaceComposition Composition =>
        composition ??= WorkspaceComposition.Attach(DirectoryPath, Vault);

    /// <summary>
    /// 把 header 重包为 <paramref name="replacement"/>。成功才更新 <see cref="Current"/>；
    /// 失败时 header 与 <see cref="Current"/> 都保持原状（ChangePassword 自身是原子的）。
    /// <para>⚠ 会做 2 次 PBKDF2-SHA256 600k（一次 Open、一次 ChangePassword）：必须在后台线程调用。</para>
    /// </summary>
    public void ReWrap(VaultCredential replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ObjectDisposedException.ThrowIf(disposed, this);
        if (replacement.Matches(Current)) return;

        using var probe = MobileVaultGuard.Open(DirectoryPath, Current);
        MobileVaultGuard.ChangePassword(probe, DirectoryPath, replacement);
        Current = replacement;
    }

    /// <summary>重新设置会话的 data key（仅在 <see cref="VaultService"/> 重新解锁后使用）。</summary>
    internal void Adopt(PortableVault replacement, VaultCredential current)
    {
        var old = vault;
        vault = replacement;
        Current = current;
        if (!ReferenceEquals(old, replacement)) old.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        vault.Dispose();
    }
}
