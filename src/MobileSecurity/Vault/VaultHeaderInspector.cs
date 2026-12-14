// src/MobileSecurity/Vault/VaultHeaderInspector.cs（新增）
namespace ApexShell.Mobile.Security;

public enum VaultHeaderKind
{
    Missing,
    /// <summary>标准受保护 header（magic = APXKEY01，84 字节）。</summary>
    Protected,
    /// <summary>桌面「不设主密码」便携模式（magic = APXOPEN1，56 字节，data key 明文）。移动端必须拒绝。</summary>
    Unprotected,
    /// <summary>尺寸或 magic 不认识。</summary>
    Corrupt
}

/// <summary>
/// 只读 workspace.key 的头部做体检。**不派生、不解密**，因此可以放心在解锁页频繁调用。
/// <para>
/// 刻意不复用 <c>PortableVault.IsProtected</c>：它是 <c>internal</c>（PortableVault.cs:112），
/// 而 T3 决定不给 Core 追加 <c>InternalsVisibleTo</c>（D-2）。这里的判定与它逐条等价：
/// 84 字节 + APXKEY01 → Protected；56 字节 + APXOPEN1 → Unprotected。
/// </para>
/// </summary>
public static class VaultHeaderInspector
{
    // 与 PortableVault.IsProtected（PortableVault.cs:112–116）逐字节等价：
    //   Protected   = Magic(8) + Salt(16) + Nonce(12) + Tag(16) + Key(32) = 84
    //   Unprotected = OpenMagic(8) + Key(32) + SHA256(32)                = 72
    public const int ProtectedLength = 8 + 16 + 12 + 16 + 32;
    public const int UnprotectedLength = 8 + 32 + 32;

    private static ReadOnlySpan<byte> ProtectedMagic => "APXKEY01"u8;
    private static ReadOnlySpan<byte> UnprotectedMagic => "APXOPEN1"u8;

    public static VaultHeaderKind Inspect(string directory)
    {
        string path = Path.Combine(directory, PortableVault.HeaderFile);
        FileStream file;
        try { file = File.OpenRead(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { return VaultHeaderKind.Missing; }

        using (file)
        {
            // PortableVault.ReadHeader 只接受 8..128 字节；越界即「不完整或版本不受支持」。
            if (file.Length is < 8 or > 128) return VaultHeaderKind.Corrupt;
            Span<byte> magic = stackalloc byte[8];
            file.ReadExactly(magic);

            if (magic.SequenceEqual(ProtectedMagic))
                return file.Length == ProtectedLength ? VaultHeaderKind.Protected : VaultHeaderKind.Corrupt;
            if (magic.SequenceEqual(UnprotectedMagic))
                return file.Length == UnprotectedLength ? VaultHeaderKind.Unprotected : VaultHeaderKind.Corrupt;
            return VaultHeaderKind.Corrupt;
        }
    }
}
