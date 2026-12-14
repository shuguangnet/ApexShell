// src/MobileSecurity/Vault/VaultKeyState.cs（新增）
using System.Security.Cryptography;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum VaultKeyState
{
    /// <summary>设备密钥能打开。</summary>
    DeviceSecret,
    /// <summary>用户主密码能打开。</summary>
    UserPassword,
    /// <summary>两个候选都打不开。</summary>
    Unknown,
    /// <summary>APXOPEN1：明文 data key。移动端视为不可接受状态。</summary>
    Unprotected
}

/// <summary>
/// 只读探测「当前 workspace.key 由哪个口令包裹」。这是导出中断恢复的核心原语：
/// <c>ChangePassword</c> 的写盘是「临时文件 + File.Move(overwrite:true)」（PortableVault.cs:93–94），
/// 所以 header 只可能处于「切换前」或「切换后」两个完整状态，用两个候选依次试开即可确定。
/// <para>
/// 探测过程只 <c>Open</c> + <c>Dispose</c>，不写任何文件。
/// </para>
/// </summary>
public static class VaultKeyStateDetector
{
    public static VaultKeyState Detect(string directory, params VaultCredential[] candidates)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(candidates);

        switch (VaultHeaderInspector.Inspect(directory))
        {
            case VaultHeaderKind.Missing or VaultHeaderKind.Corrupt: return VaultKeyState.Unknown;
            case VaultHeaderKind.Unprotected: return VaultKeyState.Unprotected;
        }

        foreach (var candidate in candidates)
        {
            if (candidate is null) continue;
            if (!CanOpen(directory, candidate.Value)) continue;
            return candidate.Kind == VaultCredentialKind.DeviceSecret
                ? VaultKeyState.DeviceSecret : VaultKeyState.UserPassword;
        }
        return VaultKeyState.Unknown;
    }

    private static bool CanOpen(string directory, string password)
    {
        try
        {
            using var vault = PortableVault.Open(directory, password);
            return true;
        }
        // 口令不对时 AesGcm 抛 AuthenticationTagMismatchException（CryptographicException 子类，
        // 桌面 UiCheck/OptionalMasterCheck.cs:64 就是 catch 这个类型）。
        catch (Exception error) when (error is CryptographicException or IOException or ArgumentException)
        {
            return false;
        }
    }
}
