// src/MobileSecurity/Storage/MobilePathPolicy.cs（新增）
using System.Text;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 移动端路径策略。
/// <para>
/// Windows 保留名（CON/PRN/AUX/NUL/CONIN$/CONOUT$/COM1-9/LPT1-9，含上标 ¹²³）在
/// iOS/Android 上**没有系统含义**，但保留这项检查有两个实际理由：
/// ① 用户可能把文件同步到 Windows/NAS；② 与 Core 的 <c>LocalChild</c> 保持一致的语义，
/// 避免「桌面能传、移动不能传」的差异。检查是**非抛出**的（sanitize 加前缀），
/// 因此不会像 `LocalChild` 那样直接阻断一次合法下载。
/// </para>
/// </summary>
public sealed class MobilePathPolicy(bool caseSensitive = false) : ILocalPathPolicy
{
    private const int MaxNameBytes = 200;      // 留余量给 .partial / 去重后缀
    private static readonly char[] Reserved = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public bool IsCaseSensitive { get; } = caseSensitive;

    public string SanitizeFileName(string remoteName)
    {
        if (string.IsNullOrEmpty(remoteName)) return "_";

        var builder = new StringBuilder(remoteName.Length);
        foreach (char c in remoteName)
        {
            if (c < 0x20 || c == 0x7F) { builder.Append('_'); continue; }
            builder.Append(Reserved.Contains(c) ? '_' : c);
        }

        string name = builder.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length == 0) name = "_";

        // 保留名判断忽略扩展名与大小写：CON、con.txt、COM1.tar.gz 全部命中。
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (IsReservedStem(stem)) name = "_" + name;

        return Truncate(name, MaxNameBytes);
    }

    public string CombineInside(string directory, string childName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string safe = SanitizeFileName(childName);
        string full = Path.GetFullPath(Path.Combine(Path.GetFullPath(directory), safe));
        if (!IsInside(directory, full))
            throw new StagingException("目标路径超出目录范围，已拒绝。");
        return full;
    }

    public bool IsInside(string directory, string candidate)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(candidate)) return false;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string full = Path.GetFullPath(candidate);
        if (string.Equals(root, Path.TrimEndingDirectorySeparator(full), StringComparison.Ordinal)) return true;

        string relative = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(relative) || relative == "..") return false;
        return !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public void ValidateStagingPath(string path, string stagingRoot)
    {
        if (!IsInside(stagingRoot, path))
            throw new StagingException("暂存路径不在受控目录内，已拒绝。");

        string name = Path.GetFileName(path);
        if (name.Length == 0 || name.Any(char.IsControl) || name.Contains(':'))
            throw new StagingException("暂存文件名不合法。");

        // 暂存目录是**平铺**结构（文件名由 PrivateDirectoryStaging 生成，不含子目录）。
        // 拒绝更深的路径，避免「合法名字 + 意外子目录」绕过 OwnedName 的命名规则。
        string parent = Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(parent),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingRoot)),
                StringComparison.Ordinal))
            throw new StagingException("暂存路径必须是平铺文件，不接受子目录。");
    }

    private static bool IsReservedStem(string stem) =>
        stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
        stem.Length == 4 &&
        (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
        "0123456789¹²³".Contains(stem[3]);

    /// <summary>按 UTF-8 字节数截断（不切坏代理对）。</summary>
    private static string Truncate(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;

        var builder = new StringBuilder(value.Length);
        int bytes = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            int size = rune.Utf8SequenceLength;
            if (bytes + size > maxBytes) break;
            builder.Append(rune.ToString());
            bytes += size;
        }
        string result = builder.ToString().TrimEnd('.', ' ');
        return result.Length == 0 ? "_" : result;
    }
}
