using System.Text;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 远端路径与远端文件名的**唯一**校验点。
/// <para>
/// 与 T3 的 <see cref="ILocalPathPolicy"/> 分工明确：
/// <list type="bullet">
/// <item><see cref="ILocalPathPolicy"/> 管"落到本机用户可见目录时的建议名"（Windows 保留名、大小写、UTF-8 截断）；</item>
/// <item>本类管"发给远端 POSIX 的名字/路径"（<c>/</c>、控制字符、<c>.</c>/<c>..</c>、255 字节上限、折叠）。</item>
/// </list>
/// 两条规则**不能合并**：把 Windows 保留名规则套到远端会拒绝合法的 Linux 文件名
/// （T3 §4.1 已就此把目录递归传输推迟），把 POSIX 规则套到本机会产生非法落盘名。
/// </para>
/// <para>
/// 与桌面的一致性：名字规则逐字对齐 <c>src/App/SessionPane.Files.cs:448-449</c> 的
/// <c>ValidRemoteName</c>（<c>text is not ("." or "..") &amp;&amp; text.Length &gt; 0 &amp;&amp;
/// !text.Contains('/') &amp;&amp; !text.Any(char.IsControl)</c>），新增的只有 255 字节上限（POSIX NAME_MAX）
/// 与 UTF-8 计数——桌面缺这两项会让创建在服务端以 <c>ENAMETOOLONG</c> 失败。
/// </para>
/// </summary>
public static class SftpPathPolicy
{
    /// <summary>与 <c>SessionPane.Tools.cs:534</c>（<c>ReceiveDirectory</c>）和 T7 的 <c>TerminalPathPolicy</c> 同口径。</summary>
    public const int MaxPathLength = 8192;

    /// <summary>POSIX <c>NAME_MAX</c>（Linux/ext4、Android、iOS APFS 均为 255 字节）。</summary>
    public const int MaxNameBytes = 255;

    /// <summary>
    /// 折叠为绝对路径：去掉 <c>.</c>、消解 <c>..</c>、合并重复 <c>/</c>、去掉尾随 <c>/</c>。
    /// 逐行对齐桌面 <c>SessionPane.Tools.cs:549-563</c> 的 <c>ResolveDirectory</c> 后半段。
    /// </summary>
    public static string Fold(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length >= MaxPathLength) throw new IOException("路径过长。");
        if (path.Any(char.IsControl)) throw new IOException("路径包含控制字符。");
        if (!path.StartsWith('/')) throw new IOException("需要使用绝对路径。");

        var parts = new List<string>();
        foreach (string item in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (item == ".") continue;
            if (item == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(item);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>
    /// 解析用户输入的目录：<c>~</c> / <c>~/x</c> / 绝对路径 / 相对当前目录。
    /// <para>
    /// 与桌面 <c>ResolveDirectory</c>（<c>SessionPane.Tools.cs:549</c>）语义相同，但**抛出**而不是静默兜底：
    /// 家目录未知时返回 <c>null</c> 会让"输入 <c>~</c>"变成"什么都没发生"，移动端用户无法区分。
    /// </para>
    /// </summary>
    public static string ResolvePath(string? currentDirectory, string? homeDirectory, string input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new IOException("请输入目录路径。");
        string text = input.Trim();
        if (text.Length >= MaxPathLength) throw new IOException("路径过长。");
        if (text.Any(char.IsControl)) throw new IOException("路径包含控制字符。");

        if (text == "~")
        {
            if (string.IsNullOrEmpty(homeDirectory)) throw new IOException("家目录未知，请使用绝对路径。");
            return Fold(homeDirectory);
        }
        if (text.StartsWith("~/", StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(homeDirectory)) throw new IOException("家目录未知，请使用绝对路径。");
            return Fold(RemoteFiles.Combine(homeDirectory, text[2..]));
        }
        if (text.StartsWith('/')) return Fold(text);

        string baseDirectory = currentDirectory ?? homeDirectory
            ?? throw new IOException("当前目录未知，请使用绝对路径。");
        return Fold(RemoteFiles.Combine(baseDirectory, text));
    }

    /// <summary>目录参数必须是绝对路径；统一折叠后再交给 <c>RemoteFiles.Combine</c>。</summary>
    public static string FoldDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new IOException("请先选择一个目录。");
        return Fold(directory.Trim());
    }

    /// <summary>远端名校验（不抛异常）。<paramref name="reason"/> 为可直接展示的中文原因。</summary>
    public static bool IsValidName(string? name, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrEmpty(name)) { reason = "名称不能为空。"; return false; }
        if (name is "." or "..") { reason = "不能使用 . 或 .. 作为名称。"; return false; }
        if (name.Contains('/')) { reason = "名称不能包含 /。"; return false; }
        if (name.Any(char.IsControl)) { reason = "名称不能包含控制字符。"; return false; }
        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes) { reason = "名称超过 255 字节。"; return false; }
        return true;
    }

    /// <summary>远端名校验（抛出）。</summary>
    public static void EnsureValidName(string? name)
    {
        if (!IsValidName(name, out string reason)) throw new IOException(reason);
    }

    /// <summary>拼接并校验：<paramref name="name"/> 必须是**单个**名字（不含 <c>/</c>）。</summary>
    public static string Child(string directory, string name)
    {
        EnsureValidName(name);
        return RemoteFiles.Combine(FoldDirectory(directory), name);
    }

    /// <summary>是否隐藏项（<c>.bashrc</c>）。<c>ListAsync</c> 已排除 <c>.</c>/<c>..</c>（<c>RemoteFiles.cs:30</c>）。</summary>
    public static bool IsHidden(string name) => name.Length > 1 && name[0] == '.';

    /// <summary>
    /// 为 <see cref="IFileStaging.ReserveAsync"/> 生成扩展名。
    /// T3 的实现只接受 <c>.</c> + 1..8 个小写字母数字（<c>PrivateDirectoryStaging.NormalizeExtension</c>），
    /// 因此 <c>a.txt~</c>、<c>a.b:c</c>、<c>noext</c> 都退化为空串（合法，只是暂存名没有扩展名）；
    /// <c>a.tar.gz</c> 只取**最后**一段 <c>.gz</c>（<see cref="Path.GetExtension(string)"/> 的语义）。
    /// </summary>
    public static string StagingExtension(string? remoteName)
    {
        if (string.IsNullOrEmpty(remoteName)) return string.Empty;
        string extension = Path.GetExtension(remoteName);
        if (extension.Length < 2) return string.Empty;

        var builder = new StringBuilder(extension.Length);
        foreach (char c in extension.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(c)) return string.Empty;
            builder.Append(char.ToLowerInvariant(c));
        }
        string normalized = builder.ToString();
        return normalized.Length is >= 1 and <= 8 ? "." + normalized : string.Empty;
    }
}
