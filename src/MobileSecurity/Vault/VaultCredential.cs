// src/MobileSecurity/Vault/VaultCredential.cs（新增）
namespace ApexShell.Mobile.Security;

public enum VaultCredentialKind { DeviceSecret, MasterPassword }

/// <summary>
/// 工作区 header 的包裹口令。**唯一**能进入 <c>PortableVault</c> 的口令类型。
/// <para>
/// 关键不变量：
/// <list type="bullet">
/// <item><see cref="Value"/> 永不为 null，长度恒 ≥ 8，且不是全空白。</item>
/// <item><see cref="VaultCredentialKind.DeviceSecret"/> 必须来自 <see cref="DeviceSecret"/>（32B 随机）。</item>
/// <item><see cref="VaultCredentialKind.MasterPassword"/> 来自用户输入，长度 ≥ 8。</item>
/// <item><see cref="ToString"/> 永远脱敏，避免被日志/异常消息带出去。</item>
/// </list>
/// </para>
/// </summary>
public sealed class VaultCredential
{
    /// <summary>与 <c>PortableVault.BuildHeader</c>（PortableVault.cs:129）的硬下限一致。</summary>
    public const int MinLength = 8;

    private VaultCredential(string value, VaultCredentialKind kind)
    {
        Value = value;
        Kind = kind;
    }

    public string Value { get; }
    public VaultCredentialKind Kind { get; }

    /// <summary>由设备密钥构造。设备密钥已是 71 字符的高熵串。</summary>
    public static VaultCredential Device(DeviceSecret secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return new VaultCredential(secret.Value, VaultCredentialKind.DeviceSecret);
    }

    /// <summary>
    /// 由用户输入构造。空/空白 → 明确拒绝（不 trim：用户可能有意保留首尾空格，
    /// 且 trim 会让「同一口令」在桌面与移动端算出不同 key）。
    /// </summary>
    public static VaultCredential Master(string? input)
    {
        if (input is null) throw new MobileVaultRuleException("必须提供主密码：移动端不允许以空口令创建工作区或切换密钥（会退化为 APXOPEN1）。");
        if (input.Length < MinLength) throw new MobileVaultRuleException($"主密码至少需要 {MinLength} 个字符。");
        if (string.IsNullOrWhiteSpace(input)) throw new MobileVaultRuleException("主密码不能只由空白字符组成。");
        return new VaultCredential(input, VaultCredentialKind.MasterPassword);
    }

    /// <summary>复用一个已知口令（例如「切回设备密钥」）。仍走完整校验。</summary>
    public static VaultCredential Reuse(string value, VaultCredentialKind kind) => kind switch
    {
        VaultCredentialKind.DeviceSecret when DeviceSecret.IsStrong(value) =>
            new VaultCredential(value, VaultCredentialKind.DeviceSecret),
        VaultCredentialKind.DeviceSecret => throw new MobileVaultRuleException("设备密钥载荷无效。"),
        _ => Master(value)
    };

    /// <summary>常数时间比较，避免口令比较被计时侧信道。</summary>
    public bool Matches(VaultCredential? other) =>
        other is not null &&
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(Value),
            System.Text.Encoding.UTF8.GetBytes(other.Value));

    public override string ToString() => $"VaultCredential({Kind}, ***)";
}

/// <summary>移动端口令/密钥防线被触发。属于编程错误或非法状态，不是用户输入错误。</summary>
public sealed class MobileVaultRuleException(string message) : InvalidOperationException(message);
