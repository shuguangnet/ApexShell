// src/MobileSecurity/Vault/VaultService.cs（新增）
using System.Security.Cryptography;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum UnlockOutcome
{
    /// <summary>解锁成功。</summary>
    Unlocked,
    /// <summary>目录里没有工作区 → 走「新建」流程（这是唯一允许 Create 的状态）。</summary>
    NotInitialized,
    /// <summary>设备密钥不可用/不匹配 → 要求输入主密码（**绝不重建**）。</summary>
    NeedsMasterPassword,
    /// <summary>APXOPEN1、header 损坏、或残留密钥与工作区不一致 → 要求恢复/清理，不允许自动修复。</summary>
    NeedsRecovery
}

public sealed record UnlockResult(UnlockOutcome Outcome, VaultSession? Session, string Message);

/// <summary>
/// 解锁编排。把 T1 §4.4 的状态图落成可测代码：
/// <code>
/// 启动
///  ├ 无 workspace.key + 有设备密钥 → NeedsRecovery（残留密钥）
///  ├ 无 workspace.key + 无设备密钥 → NotInitialized
///  ├ APXOPEN1                     → NeedsRecovery（拒绝）
///  ├ 设备密钥 Ok                  → 尝试 Open
///  │    ├ 成功                    → Unlocked(DeviceSecret)
///  │    └ 密码不匹配              → NeedsMasterPassword（**不重建**）
///  ├ 设备密钥 Missing/Unreadable  → NeedsMasterPassword / NeedsRecovery
///  └ 用户输入主密码 → Open 成功 → 可选「受控重绑定」为新的设备密钥
/// </code>
/// </summary>
public sealed class VaultService
{
    /// <summary>设备密钥在安全存储里的条目名（<c>KeyProtectorBase</c> 会加上命名空间前缀）。</summary>
    public const string DeviceSecretName = "vault.device-secret";

    private readonly string directory;
    private readonly IKeyProtector protector;
    private readonly string? pendingMarkerPath;

    public VaultService(string directory, IKeyProtector protector, string? pendingKeySwitchPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(protector);
        this.directory = Path.GetFullPath(directory);
        this.protector = protector;
        pendingMarkerPath = pendingKeySwitchPath;
    }

    public async Task<UnlockResult> OpenAsync(bool allowBiometric, CancellationToken cancellationToken)
    {
        VaultHeaderKind header = VaultHeaderInspector.Inspect(directory);
        var device = await protector.LoadAsync(DeviceSecretName, allowBiometric, cancellationToken).ConfigureAwait(false);
        bool crashedSwitch = pendingMarkerPath is not null && PendingKeySwitch.Exists(pendingMarkerPath);

        if (header == VaultHeaderKind.Missing)
        {
            // 有密钥但没有工作区：可能是用户清了 Data，也可能是迁移残留。**不能**用这个密钥
            // 顺手 Create 一个新工作区——那会让用户以为数据还在。
            return device.HasSecret
                ? new(UnlockOutcome.NeedsRecovery, null,
                    "本机保存了设备密钥，但工作区文件已不存在（可能被清理或未完成恢复）。请从 .apexbak 恢复工作区，或清除本机密钥后新建。")
                : new(UnlockOutcome.NotInitialized, null, "尚未创建工作区。");
        }

        if (header == VaultHeaderKind.Unprotected)
            return new(UnlockOutcome.NeedsRecovery, null,
                "该工作区未受口令保护（APXOPEN1）。移动端不会打开明文密钥库；请先在桌面端启用主密码，或从 .apexbak 恢复。");

        if (header == VaultHeaderKind.Corrupt)
            return new(UnlockOutcome.NeedsRecovery, null, "workspace.key 已损坏或版本不受支持，请从 .apexbak 恢复。");

        if (device.Status == KeyAccessStatus.Denied)
            return new(UnlockOutcome.NeedsMasterPassword, null, "已取消生物识别。可改用主密码解锁。");

        if (device.Status == KeyAccessStatus.Unreadable)
            return new(crashedSwitch ? UnlockOutcome.NeedsMasterPassword : UnlockOutcome.NeedsRecovery, null,
                "本机保存的设备密钥已无法解密（系统密钥库失效或被清理）。请输入工作区主密码解锁；不会重建密钥。");

        if (device.HasSecret)
        {
            try
            {
                var vault = MobileVaultGuard.Open(directory, VaultCredential.Reuse(device.Secret!, VaultCredentialKind.DeviceSecret));
                return new(UnlockOutcome.Unlocked,
                    new VaultSession(directory, vault,
                        VaultCredential.Device(DeviceSecret.FromPayload(device.Secret!)),
                        VaultCredential.Device(DeviceSecret.FromPayload(device.Secret!))),
                    "已用设备密钥解锁。");
            }
            catch (CryptographicException)
            {
                // 密钥条目完好，但打不开当前 header → 用户换过主密码（或用别的设备恢复过 Data）。
                return new(UnlockOutcome.NeedsMasterPassword, null,
                    "设备密钥与当前工作区不匹配（工作区可能已被设置为主密码保护）。请输入主密码。");
            }
            catch (Exception error) when (error is IOException or ArgumentException)
            {
                return new(UnlockOutcome.NeedsRecovery, null, $"无法打开工作区：{error.Message}");
            }
        }

        return new(UnlockOutcome.NeedsMasterPassword, null,
            crashedSwitch
                ? "上次导出未正常结束（工作区可能仍由主密码保护）。请输入主密码，解锁后会自动恢复免输入解锁。"
                : "请输入工作区主密码。");
    }

    /// <summary>
    /// 用主密码解锁（用户输入）。成功后：
    /// <list type="number">
    /// <item>删除残留的切换中标记；</item>
    /// <item>若 <paramref name="rebindDeviceSecret"/> 为 true，生成**新的**设备密钥并受控重绑定
    ///       （header 仍为 APXKEY01，数据一字不动）。这是「用户明确授权」的重建，不是静默重建。</item>
    /// </list>
    /// </summary>
    public async Task<UnlockResult> OpenWithMasterAsync(string? masterPassword, bool rebindDeviceSecret,
        CancellationToken cancellationToken)
    {
        VaultCredential credential;
        try { credential = VaultCredential.Master(masterPassword); }
        catch (MobileVaultRuleException error) { return new(UnlockOutcome.NeedsMasterPassword, null, error.Message); }

        PortableVault vault;
        try { vault = MobileVaultGuard.Open(directory, credential); }
        catch (CryptographicException)
        {
            return new(UnlockOutcome.NeedsMasterPassword, null, "主密码不正确，或 workspace.key 已损坏。");
        }
        catch (Exception error) when (error is IOException or MobileVaultRuleException)
        {
            return new(UnlockOutcome.NeedsRecovery, null, error.Message);
        }

        var session = new VaultSession(directory, vault, credential, deviceCredential: null);
        try
        {
            if (pendingMarkerPath is not null) PendingKeySwitch.Clear(pendingMarkerPath);

            if (rebindDeviceSecret)
            {
                var fresh = DeviceSecret.Generate();
                // 顺序：先改 header，再写安全存储。反过来的话，最坏情况是「密钥存在但 header 是主密码」，
                // 会让下次启动多绕一次；而本顺序的最坏情况是「header 是设备密钥但存储里没有」，
                // 落到 NeedsMasterPassword，用户体验与数据安全都更好。
                session.ReWrap(VaultCredential.Device(fresh));
                await protector.SaveAsync(DeviceSecretName, fresh.Value, cancellationToken).ConfigureAwait(false);
                session.AdoptDeviceCredential(VaultCredential.Device(fresh));
            }
            return new(UnlockOutcome.Unlocked, session, "已用主密码解锁。");
        }
        catch (Exception error)
        {
            // 重绑定失败：header 可能已是新设备密钥。用只读探测确定状态，绝不猜。
            var state = VaultKeyStateDetector.Detect(directory, session.DeviceCredentialOrNull(), credential);
            session.Dispose();
            return new(UnlockOutcome.NeedsRecovery, null,
                $"解锁成功但恢复免输入失败（当前密钥状态：{state}）。请重新输入主密码；工作区数据未受影响。");
        }
    }

    /// <summary>用户明确要求「清除本机设备密钥」（数据仍受主密码保护）。</summary>
    public Task<bool> ForgetDeviceSecretAsync(CancellationToken cancellationToken) =>
        protector.RemoveAsync(DeviceSecretName, cancellationToken);
}
