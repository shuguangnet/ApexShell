// src/MobileSecurity/Workspace/MasterPasswordService.cs（新增）
namespace ApexShell.Mobile.Security;

public enum MasterPasswordStatus
{
    /// <summary>成功后会话已失效，UI 必须用新口令重新解锁（最简单也最安全的收尾）。</summary>
    RequiresRelock,
    Rejected,
}

public sealed record MasterPasswordResult(MasterPasswordStatus Status, string? Message);

/// <summary>
/// 主密码管理。三条命令都在**后台线程**执行（每条 1–2 次 PBKDF2-SHA256 600k，T3 §2.10 已注明代价）。
/// <para>
/// 硬约束（全部来自 T3）：
/// <list type="bullet">
/// <item>口令只能经 <see cref="VaultCredential.Master"/> 构造（null/&lt;8/全空白直接抛）。</item>
/// <item>header 只能经 <see cref="MobileVaultGuard"/> 重包（禁止 null）。</item>
/// <item>写安全存储与改 header 的顺序：<b>先 header、后存储</b>；删除时反过来<b>先 header、后删除</b>。</item>
/// </list>
/// </para>
/// </summary>
public sealed class MasterPasswordService
{
    private readonly VaultSession session;
    private readonly IKeyProtector protector;

    public MasterPasswordService(VaultSession session, IKeyProtector protector)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(protector);
        this.session = session;
        this.protector = protector;
    }

    /// <summary>
    /// 设备密钥模式 → 主密码模式（关闭免输入）。
    /// <para>
    /// 顺序与崩溃分析：
    /// <list type="number">
    /// <item><c>ReWrap(Master(new))</c>：header 变主密码（`PortableVault.ChangePassword` 是临时文件 + `File.Move`，原子）。</item>
    /// <item>删除安全存储里的设备密钥。**若这一步失败也不致命**：header 已是主密码，残留的设备密钥打不开它，
    ///       下次启动落到 NeedsMasterPassword（正确行为）。</item>
    /// <item>销毁会话 → UI 要求用新主密码重新解锁。销毁是必需的：T3 的 `VaultSession` 内部仍记着旧设备凭据，
    ///       若继续用它导出，会把 header 又切回设备密钥（而存储里已删掉）。</item>
    /// </list>
    /// </para>
    /// </summary>
    public async Task<MasterPasswordResult> EnableAsync(string newMasterPassword, CancellationToken cancellationToken)
    {
        VaultCredential credential;
        try { credential = VaultCredential.Master(newMasterPassword); }
        catch (MobileVaultRuleException error) { return Rejected(error.Message); }

        if (session.Current.Kind == VaultCredentialKind.MasterPassword)
            return await ChangeAsync(newMasterPassword, cancellationToken).ConfigureAwait(false);

        try
        {
            await Task.Run(() => session.ReWrap(credential), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or System.Security.Cryptography.CryptographicException
                                          or MobileVaultRuleException or ArgumentException)
        {
            return Rejected($"未能设置主密码：{error.Message}");
        }

        try { await protector.RemoveAsync(VaultService.DeviceSecretName, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // 不阻断：header 已是主密码，残留设备密钥打不开它。
        }

        session.Dispose();
        return new(MasterPasswordStatus.RequiresRelock, "主密码已设置。请用新主密码解锁。");
    }

    /// <summary>主密码模式 → 新主密码（header 原子替换，会话可继续用；为一致性仍要求重新解锁）。</summary>
    public async Task<MasterPasswordResult> ChangeAsync(string newMasterPassword, CancellationToken cancellationToken)
    {
        VaultCredential credential;
        try { credential = VaultCredential.Master(newMasterPassword); }
        catch (MobileVaultRuleException error) { return Rejected(error.Message); }

        if (session.Current.Kind != VaultCredentialKind.MasterPassword)
            return Rejected("当前工作区不是主密码模式，请先设置主密码。");

        try { await Task.Run(() => session.ReWrap(credential), cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or System.Security.Cryptography.CryptographicException
                                          or MobileVaultRuleException or ArgumentException)
        {
            return Rejected($"未能修改主密码：{error.Message}");
        }

        session.Dispose();
        return new(MasterPasswordStatus.RequiresRelock, "主密码已更新。请用新主密码解锁。");
    }

    /// <summary>
    /// 主密码模式 → 设备密钥模式（重新开启免输入）。
    /// <para>
    /// 与 T3 `VaultService.OpenWithMasterAsync(rebindDeviceSecret: true)` 同一顺序：先生成新设备密钥并**改 header**，
    /// 再把新密钥写进安全存储。反序的最坏情况是「存储里有新密钥、header 还是主密码」→ 下次多输一次主密码。
    /// </para>
    /// </summary>
    public async Task<MasterPasswordResult> DisableAsync(string currentMasterPassword, CancellationToken cancellationToken)
    {
        VaultCredential current;
        try { current = VaultCredential.Master(currentMasterPassword); }
        catch (MobileVaultRuleException error) { return Rejected(error.Message); }

        DeviceSecret fresh = DeviceSecret.Generate();
        try
        {
            using var probe = await Task.Run(() => MobileVaultGuard.Open(session.DirectoryPath, current), cancellationToken)
                .ConfigureAwait(false);
            await Task.Run(() => MobileVaultGuard.ChangePassword(probe, session.DirectoryPath, VaultCredential.Device(fresh)),
                cancellationToken).ConfigureAwait(false);
            await protector.SaveAsync(VaultService.DeviceSecretName, fresh.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or System.Security.Cryptography.CryptographicException
                                          or MobileVaultRuleException or ArgumentException or InvalidOperationException)
        {
            return Rejected($"未能关闭主密码：{error.Message}");
        }

        session.Dispose();
        return new(MasterPasswordStatus.RequiresRelock, "已改用设备密钥解锁（需要生物识别或系统凭据）。");
    }

    private static MasterPasswordResult Rejected(string message) => new(MasterPasswordStatus.Rejected, message);
}
