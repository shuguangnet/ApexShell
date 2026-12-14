using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>一次删除的前置说明（UI 据此显示"文件直接删除；目录必须为空"）。</summary>
public sealed record SftpDeletePlan(
    IReadOnlyList<RemoteEntry> Entries,
    int Files,
    int Directories,
    int Links)
{
    public bool NeedsConfirmation => Entries.Count > 0;

    /// <summary>逐字对齐桌面确认文案（<c>SessionPane.Files.cs:484-487</c>）。</summary>
    public string Summary(int selected) => selected == 1
        ? $"删除「{Entries[0].Path}」？文件会直接删除；目录必须为空。"
        : $"删除选中的 {selected} 项？文件会直接删除；目录必须为空。";
}

public sealed record SftpDeleteFailure(RemoteEntry Entry, string Reason);

public sealed record SftpDeleteResult(int Removed, IReadOnlyList<SftpDeleteFailure> Failures)
{
    public bool AllRemoved => Failures.Count == 0;
}

/// <summary>
/// 远端文件操作：新建目录 / 新建空文件 / 重命名 / 删除 / 权限。
/// <para>
/// 每个方法都**先**用 <see cref="SftpPathPolicy"/> 校验名字，再走 Core 的对应方法，
/// 桌面行为逐字对齐（<c>SessionPane.Files.cs:451-508</c>）：
/// <list type="bullet">
/// <item>重命名拒绝 <c>.</c>/<c>..</c>/<c>/</c>/控制字符；同名校验交给服务端；</item>
/// <item>删除：目录用 <c>DeleteDirectoryAsync</c>（**非递归**），非空目录由服务端报错并作为逐项失败回报；</item>
/// <item>权限：<c>SetModeAsync</c> 只接受 3 位八进制，且 Core 会拒绝符号链接与 uid/gid/sticky 位
///       （<c>RemoteFiles.cs:113-118</c>）。</item>
/// </list>
/// </para>
/// </summary>
public sealed class SftpFileOperations(ISftpTabSessions sessions)
{
    public ISftpTabSessions Sessions { get; } = sessions ?? throw new ArgumentNullException(nameof(sessions));

    /// <summary>删除前置计划（纯函数）。</summary>
    public static SftpDeletePlan PlanDelete(IEnumerable<RemoteEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        RemoteEntry[] list = entries.Where(static x => x is not null).ToArray();
        return new SftpDeletePlan(
            list,
            list.Count(static x => !x.Directory),
            list.Count(static x => x.Directory && !x.SymbolicLink),
            list.Count(static x => x.SymbolicLink));
    }

    /// <summary>在当前目录建一个子目录。</summary>
    public async Task<string> CreateDirectoryAsync(string directory, string name, CancellationToken cancellationToken)
    {
        string path = SftpPathPolicy.Child(directory, name);
        ISftpFileSession session = await Sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
        await session.CreateDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
        return path;
    }

    /// <summary>新建空文件（桌面"新建文件"，<c>RemoteFiles.CreateEmptyAsync</c>）。</summary>
    public async Task<string> CreateEmptyFileAsync(string directory, string name, CancellationToken cancellationToken)
    {
        string path = SftpPathPolicy.Child(directory, name);
        ISftpFileSession session = await Sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
        await session.CreateEmptyAsync(path, cancellationToken).ConfigureAwait(false);
        return path;
    }

    /// <summary>重命名（同目录内改名，与桌面一致）。</summary>
    public async Task<string> RenameAsync(RemoteEntry entry, string newName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        SftpPathPolicy.EnsureValidName(newName);
        if (string.Equals(entry.Name, newName, StringComparison.Ordinal)) return entry.Path;

        string target = RemoteFiles.Combine(RemoteFiles.Parent(entry.Path), newName);
        ISftpFileSession session = await Sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
        await session.RenameAsync(entry.Path, target, cancellationToken).ConfigureAwait(false);
        return target;
    }

    /// <summary>
    /// 批量删除。逐项执行、逐项记失败（桌面 <c>SessionPane.Files.cs:482-500</c> 同口径：
    /// 一项失败不阻断其余项），返回 <see cref="SftpDeleteResult"/> 供状态条展示。
    /// </summary>
    public async Task<SftpDeleteResult> DeleteAsync(
        IEnumerable<RemoteEntry> entries,
        CancellationToken cancellationToken)
    {
        SftpDeletePlan plan = PlanDelete(entries);
        if (plan.Entries.Count == 0) return new SftpDeleteResult(0, []);

        ISftpFileSession session = await Sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
        var failures = new List<SftpDeleteFailure>();
        int removed = 0;
        foreach (RemoteEntry entry in plan.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // 符号链接按"文件"删除，绝不递归进目标（桌面同）。
                await session.RemoveAsync(entry.Path, entry.Directory && !entry.SymbolicLink, cancellationToken)
                    .ConfigureAwait(false);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failures.Add(new SftpDeleteFailure(entry, error.Message));
            }
        }
        return new SftpDeleteResult(removed, failures);
    }

    /// <summary>修改权限（3 位八进制）。</summary>
    public async Task SetModeAsync(RemoteEntry entry, string digits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.SymbolicLink) throw new IOException("请打开链接的实际目标文件。");
        if (!SftpPermissions.TryNormalize(digits, out string normalized))
            throw new IOException("请填写三位八进制权限（例如 644）。");
        ISftpFileSession session = await Sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
        await session.SetModeAsync(entry.Path, normalized, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// 权限位与三位八进制之间的纯转换（UI 是 9 个开关，Core 要 3 个数字：
/// <c>RemoteFiles.cs:113-131</c>）。
/// </summary>
public static class SftpPermissions
{
    /// <summary>9 个开关 → "rwxr-xr-x" 形状的展示串。</summary>
    public static string ToSymbolic(bool ownerRead, bool ownerWrite, bool ownerExecute,
        bool groupRead, bool groupWrite, bool groupExecute,
        bool othersRead, bool othersWrite, bool othersExecute)
    {
        Span<char> text = stackalloc char[9];
        text[0] = ownerRead ? 'r' : '-';
        text[1] = ownerWrite ? 'w' : '-';
        text[2] = ownerExecute ? 'x' : '-';
        text[3] = groupRead ? 'r' : '-';
        text[4] = groupWrite ? 'w' : '-';
        text[5] = groupExecute ? 'x' : '-';
        text[6] = othersRead ? 'r' : '-';
        text[7] = othersWrite ? 'w' : '-';
        text[8] = othersExecute ? 'x' : '-';
        return new string(text);
    }

    /// <summary>9 个开关 → 三位八进制（例如 644 / 755）。</summary>
    public static string ToDigits(bool ownerRead, bool ownerWrite, bool ownerExecute,
        bool groupRead, bool groupWrite, bool groupExecute,
        bool othersRead, bool othersWrite, bool othersExecute)
    {
        int value = (ownerRead ? 4 : 0) | (ownerWrite ? 2 : 0) | (ownerExecute ? 1 : 0);
        value = value * 8 + ((groupRead ? 4 : 0) | (groupWrite ? 2 : 0) | (groupExecute ? 1 : 0));
        value = value * 8 + ((othersRead ? 4 : 0) | (othersWrite ? 2 : 0) | (othersExecute ? 1 : 0));
        return value.ToString("000", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>校验并归一化三位八进制；拒绝 <c>888</c>、<c>64</c>、<c>0644</c>、空串。</summary>
    public static bool TryNormalize(string? digits, out string normalized)
    {
        normalized = string.Empty;
        if (digits is null || digits.Length != 3) return false;
        foreach (char c in digits)
            if (c is < '0' or > '7') return false;
        normalized = digits;
        return true;
    }

    /// <summary>显示串（"drwxr-xr-x"）→ 三位八进制；解析失败返回 <c>null</c>（UI 显示"未知"）。</summary>
    public static string? FromDisplayMode(string? displayMode)
    {
        if (displayMode is null || displayMode.Length < 10) return null;
        int bit(int index, char flag) => displayMode[index] == flag ? 1 : 0;
        return ToDigits(
            bit(1, 'r') == 1, bit(2, 'w') == 1, bit(3, 'x') == 1,
            bit(4, 'r') == 1, bit(5, 'w') == 1, bit(6, 'x') == 1,
            bit(7, 'r') == 1, bit(8, 'w') == 1, bit(9, 'x') == 1);
    }
}
