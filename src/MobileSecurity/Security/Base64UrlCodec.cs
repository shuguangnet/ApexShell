// src/MobileSecurity/Security/Base64UrlCodec.cs（新增）
using System.Security.Cryptography;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 无填充 base64url。刻意不依赖 <c>System.Buffers.Text.Base64Url</c>（版本可用性待实测），
/// 也不依赖任何第三方包。
/// </summary>
internal static class Base64UrlCodec
{
    internal static string Encode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[]? TryDecode(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 96) return null;
        foreach (char c in text)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) return null;

        string padded = text.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 0: break;
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
            default: return null;
        }
        try { return Convert.FromBase64String(padded); }
        catch (FormatException) { return null; }
    }
}
