// src/MobileSecurity/Security/IKeyProtector.cs（新增）
namespace ApexShell.Mobile.Security;

public enum KeyAccessStatus
{
    /// <summary>取到并通过了载荷自校验。</summary>
    Ok,
    /// <summary>存储里没有这个条目（应用数据被清理 / 设备迁移 / Keychain 条目消失）。</summary>
    Missing,
    /// <summary>条目存在但无法解密或载荷损坏（Keystore 密钥失效、被截断、被篡改）。</summary>
    Unreadable,
    /// <summary>用户取消或拒绝了生物识别。</summary>
    Denied
}

/// <summary>
/// 设备密钥的读取结果。<see cref="Secret"/> 只在 <see cref="KeyAccessStatus.Ok"/> 时非空。
/// <see cref="Error"/> 只用于日志与诊断：**永远不要**把它拼进给用户看的文案，也不要把 Secret 放进去。
/// </summary>
public readonly record struct KeyAccessResult(KeyAccessStatus Status, string? Secret, Exception? Error)
{
    public static KeyAccessResult Ok(string secret) => new(KeyAccessStatus.Ok, secret, null);
    public static KeyAccessResult Missing() => new(KeyAccessStatus.Missing, null, null);
    public static KeyAccessResult Unreadable(Exception error) => new(KeyAccessStatus.Unreadable, null, error);
    public static KeyAccessResult Denied() => new(KeyAccessStatus.Denied, null, null);

    public bool HasSecret => Status == KeyAccessStatus.Ok && Secret is { Length: > 0 };
}

/// <summary>
/// 设备密钥托管。语义边界（与 T1 §2.4.1、T2 §4.7 一致）：
/// <list type="bullet">
/// <item>只保管「高熵设备密钥字符串」，本层不知道 workspace.key、不知道 PortableVault。</item>
/// <item>Load 的任何失败路径都**不得**写入、删除或重建条目（防止「看起来能进但数据全空」）。</item>
/// <item>Save 只在显式初始化 / 用户授权的重绑定时调用。</item>
/// </list>
/// </summary>
public interface IKeyProtector
{
    /// <summary>
    /// 读取设备密钥。<paramref name="allowBiometric"/> = false 时只读不弹生物识别
    /// （用于「有没有设备密钥」的存在性判断）。
    /// </summary>
    Task<KeyAccessResult> LoadAsync(string name, bool allowBiometric, CancellationToken cancellationToken);

    /// <summary>写入设备密钥。调用方负责保证 <paramref name="secret"/> 满足 <see cref="DeviceSecret"/> 的强度。</summary>
    Task SaveAsync(string name, string secret, CancellationToken cancellationToken);

    /// <summary>删除设备密钥（只在用户明确「清除本机密钥」时调用）。</summary>
    Task<bool> RemoveAsync(string name, CancellationToken cancellationToken);
}
