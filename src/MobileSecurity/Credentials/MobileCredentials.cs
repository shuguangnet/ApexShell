// src/MobileSecurity/Credentials/MobileCredentials.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 移动端凭据存储。**委托**给 <see cref="PortableCredentials"/>（保 byte-for-byte 兼容：
/// 同一个 `ssh-credentials.apx`、同一个 <c>SshCredentialIdentity</c>、同一个 AES-GCM AAD），
/// 只在其上补三条移动端语义：
/// <list type="number">
/// <item>空/空白 secret 的 <see cref="Save"/> 视为 <see cref="Forget"/>（防止写入空串后
///       `Read()` 返回 "" 被 UI 当成「已保存密码」——SessionPane.xaml.cs:166 用的是 `is { } saved`）。</item>
/// <item>secret 长度上限 4096（Windows 实现的上限是 1280，这里取更宽但仍有界，防止畸形输入把
///       `ssh-credentials.apx` 撑爆；Core 没有长度检查）。</item>
/// <item>不缓存明文：每次 Read 都走一次 AES-GCM 解密（与桌面同行为，不额外放大内存暴露面）。</item>
/// </list>
/// </summary>
public sealed class MobileCredentials : ISshCredentials, IPasswordPresence
{
    public const int MaxSecretLength = 4096;

    private readonly PortableCredentials inner;

    public MobileCredentials(PortableCredentials inner) =>
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <summary>供装配层在需要时访问底层实现（例如 30 天清理的 <c>ForgetExpired</c> 是 internal，
    /// 移动端不调用它，因此这里只暴露只读引用用于诊断，不暴露写能力）。</summary>
    public PortableCredentials Inner => inner;

    public string? Read(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return inner.Read(server);
    }

    public void Save(ServerProfile server, string secret)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (secret is null) throw new ArgumentNullException(nameof(secret));
        if (string.IsNullOrWhiteSpace(secret)) { Forget(server); return; }
        if (secret.Length > MaxSecretLength)
            throw new ArgumentException($"密码超过 {MaxSecretLength} 个字符的上限。", nameof(secret));
        inner.Save(server, secret);
    }

    public void Forget(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        inner.Forget(server);
    }

    public bool HasPassword(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return inner.HasPassword(server);
    }

    /// <summary>把旧版/其他来源的凭据迁入本工作区。仅允许 SSH 连接（与 Core 的行为一致）。</summary>
    public int MigrateFrom(ISshCredentials source, IEnumerable<ServerProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(profiles);
        return inner.MigrateFrom(source, profiles);
    }
}
