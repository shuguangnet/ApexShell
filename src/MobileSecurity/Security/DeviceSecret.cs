// src/MobileSecurity/Security/DeviceSecret.cs（新增）
using System.Security.Cryptography;
using System.Text;

namespace ApexShell.Mobile.Security;

public enum DeviceSecretParse { Ok, Empty, Malformed, BadChecksum, WrongLength }

/// <summary>
/// 设备密钥：32 字节 CSPRNG，编码为 <c>APXDS1|base64url(32B)|base64url(sha256(32B)[..8])</c>。
/// <para>
/// 为什么要 ≥ 8 个字符：<c>PortableVault.BuildHeader</c>（PortableVault.cs:129）对
/// 长度 &lt; 8 直接抛 <see cref="ArgumentException"/>，而本载荷编码后恒为 71 字符。
/// </para>
/// <para>
/// 为什么不直接存裸串：见 §2.3 开头。载荷让「条目损坏」与「密码不匹配」成为两个可区分的状态。
/// </para>
/// </summary>
public sealed class DeviceSecret
{
    public const int SizeInBytes = 32;          // 256 bit
    private const string Prefix = "APXDS1";      // 载荷版本；升级格式必须改前缀
    private const int ChecksumBytes = 8;

    private DeviceSecret(string value) => Value = value;

    /// <summary>可直接作为 <c>PortableVault</c> 的 password 使用（长度 71 ≥ 8）。</summary>
    public string Value { get; }

    public static DeviceSecret Generate()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(SizeInBytes);
        try { return new DeviceSecret(Encode(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>用调用方提供的 32 字节构造（测试与「从备份/口令派生」的显式路径）。</summary>
    public static DeviceSecret FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != SizeInBytes) throw new ArgumentException($"设备密钥必须正好 {SizeInBytes} 字节。", nameof(bytes));
        return new DeviceSecret(Encode(bytes));
    }

    public static DeviceSecretParse Parse(string? payload, out DeviceSecret? secret)
    {
        secret = null;
        if (string.IsNullOrWhiteSpace(payload)) return DeviceSecretParse.Empty;

        string[] parts = payload.Split('|');
        if (parts.Length != 3 || parts[0] != Prefix) return DeviceSecretParse.Malformed;

        byte[]? bytes = Base64UrlCodec.TryDecode(parts[1]);
        byte[]? checksum = Base64UrlCodec.TryDecode(parts[2]);
        if (bytes is null || checksum is null) return DeviceSecretParse.Malformed;
        try
        {
            if (bytes.Length != SizeInBytes) return DeviceSecretParse.WrongLength;
            if (checksum.Length != ChecksumBytes) return DeviceSecretParse.BadChecksum;
            var expected = SHA256.HashData(bytes).AsSpan(0, ChecksumBytes);
            if (!CryptographicOperations.FixedTimeEquals(expected, checksum)) return DeviceSecretParse.BadChecksum;
            secret = new DeviceSecret(payload);
            return DeviceSecretParse.Ok;
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            if (checksum is not null) CryptographicOperations.ZeroMemory(checksum);
        }
    }

    /// <summary>
    /// 强度判定：能解析 + 32 字节（熵 256 bit）。注意这**不是**「用户主密码强度」判定，
    /// 用户主密码只要求 ≥ 8 且非全空白（与 Core 一致，见 <see cref="VaultCredential"/>）。
    /// </summary>
    public static bool IsStrong(string? value) => Parse(value, out _) == DeviceSecretParse.Ok;

    private static string Encode(ReadOnlySpan<byte> bytes)
    {
        Span<byte> checksum = stackalloc byte[ChecksumBytes];
        SHA256.HashData(bytes, checksum);
        return string.Concat(Prefix, "|", Base64UrlCodec.Encode(bytes), "|", Base64UrlCodec.Encode(checksum));
    }

    /// <summary>
    /// 明确禁止把它写进日志/异常。诊断需要时只输出前缀与长度。
    /// </summary>
    public override string ToString() => $"{Prefix}|<{SizeInBytes} bytes>";
}
