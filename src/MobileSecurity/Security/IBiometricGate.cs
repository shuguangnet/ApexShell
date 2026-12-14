// src/MobileSecurity/Security/IBiometricGate.cs（新增）
namespace ApexShell.Mobile.Security;

public enum BiometricVerdict
{
    /// <summary>本设备不可用（未录入指纹/面容、硬件缺失、被策略禁用）→ 调用方按「不启用生物识别」继续。</summary>
    Unavailable,
    /// <summary>用户通过。</summary>
    Allowed,
    /// <summary>用户取消或拒绝。</summary>
    Denied,
    /// <summary>尝试次数超限/被锁定 → 必须回落到主密码，不得重试。</summary>
    LockedOut
}

/// <summary>
/// 生物识别「门」。刻意只返回裁决，不返回任何秘密：
/// 设备密钥始终来自 <see cref="IKeyProtector"/>，生物识别只是放行条件之一。
/// </summary>
public interface IBiometricGate
{
    /// <summary>是否可用（不弹窗）。用于决定 UI 是否显示「用面容/指纹解锁」。</summary>
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken);

    /// <summary>弹窗验证。<paramref name="reason"/> 会显示在系统弹窗里（不得含主机名/用户名）。</summary>
    Task<BiometricVerdict> AuthenticateAsync(string reason, CancellationToken cancellationToken);
}
