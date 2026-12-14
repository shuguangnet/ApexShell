// src/MobileSecurity/Keys/MobileKeyInspector.cs（新增）
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 「这份私钥需要口令吗」的字节版判定。逐条复刻 <see cref="SshKeyFile.RequiresPassphrase"/> 的语义，
/// 但输入是 <c>byte[]</c>（移动端拿不到可信路径）：
/// <list type="bullet">
/// <item>用同一个 <see cref="PrivateKeyFile"/> 构造器（SshKeyLibrary.cs:130 也是 <c>new PrivateKeyFile(stream, …)</c>）。</item>
/// <item><see cref="SshPassPhraseNullOrEmptyException"/> → 需要口令。</item>
/// <item>其余已知解析异常 → <see cref="IOException"/>，文案与 Core 完全一致（「无法识别这份 SSH 私钥。请选择 OpenSSH 或 PEM 格式的私钥文件。」）。</item>
/// </list>
/// 一致性由 §5.7 的「同一 fixture，路径版 vs 字节版结论必须相同」用例保证。
/// </summary>
public static class MobileKeyInspector
{
    public const int MaxBytes = 1_048_576;   // 与 SshKeyLibrary.Save 的上限一致（SshKeyLibrary.cs:34）

    public static bool RequiresPassphrase(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) throw new IOException("私钥文件为空。");
        if (bytes.Length > MaxBytes) throw new IOException("请选择有效的 SSH 私钥文件（不超过 1 MB）。");

        // PrivateKeyFile 只接受 Stream，因此必须复制一份可读缓冲。
        // 这份副本同样是明文私钥：用完（含异常路径）必须清零，否则等于把 §3.3 的
        // 「不落盘 + 及时清零」约束在内存里打了个洞。
        byte[] buffer = bytes.ToArray();
        try
        {
            using var stream = new MemoryStream(buffer, writable: false);
            try
            {
                using var key = new PrivateKeyFile(stream);
                return false;
            }
            catch (SshPassPhraseNullOrEmptyException) { return true; }
            catch (Exception error) when (error is SshException or ArgumentException or FormatException
                or CryptographicException or NotSupportedException)
            {
                throw new IOException("无法识别这份 SSH 私钥。请选择 OpenSSH 或 PEM 格式的私钥文件。", error);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>
    /// 公钥嗅探（启发式）。桌面靠扩展名（<c>SshKeyLibrary.Save</c> 的 <c>.pub</c> 检查，:31），
    /// 移动端的 SAF URL 不保证带扩展名，因此只能看内容。
    /// <para>
    /// 这是**提示性**检查：漏判的后果是后续 <see cref="SshKeyLibrary.Import"/> 抛
    /// 「无法打开私钥」，不会造成安全问题；误判的后果是拒绝一把合法私钥，因此只在
    /// 明确的公钥特征下返回 true。
    /// </para>
    /// </summary>
    public static bool LooksLikePublicKey(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes) return false;
        var head = bytes[..Math.Min(bytes.Length, 256)];
        string text = System.Text.Encoding.ASCII.GetString(head);

        if (text.Contains("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal)) return true;
        if (text.Contains("-----BEGIN RSA PUBLIC KEY-----", StringComparison.Ordinal)) return true;
        if (text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)) return true;
        if (text.Contains("PRIVATE KEY", StringComparison.Ordinal)) return false;   // 私钥优先

        // OpenSSH 公钥的单行形式：ssh-ed25519 AAAA… / ssh-rsa AAAA… / ecdsa-sha2-… / sk-ssh-…
        string firstLine = text.Split('\n', 2)[0].Trim();
        return firstLine.StartsWith("ssh-", StringComparison.Ordinal)
            || firstLine.StartsWith("ecdsa-", StringComparison.Ordinal)
            || firstLine.StartsWith("sk-ssh-", StringComparison.Ordinal)
            || firstLine.StartsWith("sk-ecdsa-", StringComparison.Ordinal);
    }
}
