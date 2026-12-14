namespace ApexShell.Mobile.Security;

/// <summary>
/// POSIX shell 的单引号转义，逐字符对齐桌面 <c>src/App/SessionPane.Tools.cs</c> 的
/// <c>private static string ShellQuote(string path) =&gt;
/// "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'"</c>。
/// <para>
/// 与桌面的一处**有意差异**：桌面在 <c>SyncTerminalDirectory</c> 里先用
/// <c>path.Any(char.IsControl)</c> 挡掉控制字符，再调 <c>ShellQuote</c>；
/// 移动端把"校验 + 拒绝"内聚到本类，调用方无法绕过。
/// 返回 false 而不是抛异常，让协同器把"为什么没发"回报给 UI。
/// </para>
/// </summary>
public static class PosixShellQuote
{
    /// <summary>
    /// cd 命令前缀，照搬桌面 <c>SyncTerminalDirectory</c> 的 <c>" cd -- " + ShellQuote(path) + "\r"</c>：
    /// 前导空格让 <c>HISTCONTROL=ignorespace</c> 的 shell 不把联动 cd 记进历史；
    /// <c>--</c> 阻止以 <c>-</c> 开头的目录名被当作选项。
    /// </summary>
    public const string CdPrefix = " cd -- ";

    /// <summary>命令终止符（回车）。桌面同样用 <c>"\r"</c>。</summary>
    public const string CdTerminator = "\r";

    /// <summary>
    /// 把绝对路径包成单引号字面量。
    /// <para>拒绝规则：<see cref="TerminalPathPolicy.IsValid"/> 已挡掉空串、≥8192、控制字符、
    /// 非 <c>/</c>/<c>~</c> 前缀；这里再加"必须是绝对路径"一条 —— <c>cd</c> 的入参只能是
    /// <see cref="TerminalDirectoryTracker.Resolve"/> 之后的结果。</para>
    /// </summary>
    public static bool TryQuote(string? path, out string quoted)
    {
        quoted = string.Empty;
        if (!TerminalPathPolicy.IsValid(path)) return false;
        string value = path!;
        if (!value.StartsWith('/')) return false;
        quoted = "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return true;
    }

    /// <summary>生成完整命令行（含前导空格与 <c>\r</c>）。失败时 <paramref name="command"/> 为空串。</summary>
    public static bool TryBuildCd(string? absolutePath, out string command)
    {
        command = string.Empty;
        if (!TryQuote(absolutePath, out string quoted)) return false;
        command = CdPrefix + quoted + CdTerminator;
        return true;
    }
}
