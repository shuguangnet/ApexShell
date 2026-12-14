// src/MobileSecurity/Security/KeyProtectorBase.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// <see cref="IKeyProtector"/> 的全部语义实现。平台子类只需要提供 <see cref="ISecretStore"/>
/// 与可选的 <see cref="IBiometricGate"/>，因此「设备密钥丢失不静默重建」这条红线
/// 对 iOS/Android/测试替身**完全一致**，不依赖平台行为。
/// </summary>
public abstract class KeyProtectorBase : IKeyProtector
{
    /// <summary>存储键的命名空间。只允许 <c>[a-z0-9.-]</c>，避免 Keychain service/account 与
    /// Android SharedPreferences 键的限制差异。</summary>
    private const string KeyPrefix = "apexshell.v1.";

    private readonly ISecretStore store;
    private readonly IBiometricGate? biometrics;

    protected KeyProtectorBase(ISecretStore store, IBiometricGate? biometrics = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.biometrics = biometrics;
    }

    public async Task<KeyAccessResult> LoadAsync(string name, bool allowBiometric, CancellationToken cancellationToken)
    {
        string storageKey = StorageKey(name);

        // ── 第一步：只读，任何异常都不得触发写入/删除（P1） ─────────────────────────
        string? payload;
        try
        {
            payload = await store.GetAsync(storageKey, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            // Android: Keystore 密钥被永久失效（换锁屏/新增指纹/系统迁移）通常在这里抛。
            // iOS: Keychain 条目存在但 access control 不满足时同样在这里抛。
            // 两种都必须归为 Unreadable（→ 主密码恢复），**绝不能**当成 Missing（→ 误重建）。
            return KeyAccessResult.Unreadable(error);
        }

        if (string.IsNullOrEmpty(payload)) return KeyAccessResult.Missing();

        switch (DeviceSecret.Parse(payload, out var secret))
        {
            case DeviceSecretParse.Ok:
                break;
            case DeviceSecretParse.Empty:
                return KeyAccessResult.Missing();
            default:
                // 截断/篡改/版本不认识：条目在，但内容不可信。
                return KeyAccessResult.Unreadable(new InvalidDataException("设备密钥条目格式不受支持。"));
        }

        // ── 第二步：可选的生物识别门（只放行，不参与秘密） ───────────────────────
        if (allowBiometric && biometrics is not null && await IsBiometricAvailableAsync().ConfigureAwait(false))
        {
            BiometricVerdict verdict;
            try
            {
                verdict = await biometrics.AuthenticateAsync("解锁 ApexShell 工作区", cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { return KeyAccessResult.Unreadable(error); }

            switch (verdict)
            {
                case BiometricVerdict.Allowed:
                    break;
                case BiometricVerdict.Denied:
                case BiometricVerdict.LockedOut:
                    return KeyAccessResult.Denied();
                case BiometricVerdict.Unavailable:
                    // 生物识别刚刚变得不可用（例如用户在设置里删掉了全部指纹）：
                    // 这不是失败，而是「这次不启用生物识别」，继续返回密钥。
                    break;
            }
        }

        return KeyAccessResult.Ok(secret!.Value);
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        if (!DeviceSecret.IsStrong(secret))
            throw new ArgumentException("设备密钥必须是 32 字节随机值的 APXDS1 载荷。", nameof(secret));
        await store.SetAsync(StorageKey(name), secret, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> RemoveAsync(string name, CancellationToken cancellationToken) =>
        store.RemoveAsync(StorageKey(name), cancellationToken);

    private async Task<bool> IsBiometricAvailableAsync()
    {
        try { return await biometrics!.IsAvailableAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { return false; }   // 探测失败 = 不启用生物识别，不阻断解锁
    }

    private static string StorageKey(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("存储键不能为空。", nameof(name));
        foreach (char c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))
                throw new ArgumentException("存储键只能包含 ASCII 字母、数字、点与连字符。", nameof(name));
        return KeyPrefix + name;
    }
}
