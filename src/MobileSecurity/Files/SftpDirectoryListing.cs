using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>目录排序键（移动端在**本地**排序，不额外触发 SFTP 列表请求）。</summary>
public enum SftpSortMode
{
    /// <summary>名称（不区分大小写）——与 <c>RemoteFiles.ListAsync</c> 的默认次序同口径。</summary>
    Name = 0,

    /// <summary>大小（目录恒为 0，仍在所在分组内）。</summary>
    Size = 1,

    /// <summary>修改时间（UTC 比较）。</summary>
    Modified = 2,
}

/// <summary>
/// 目录视图选项。<see cref="Filter"/> 只做"名称包含"，逐字对齐桌面文件筛选
/// （<c>SessionPane.FileActions.cs:48-57</c> 的 <c>UpdateFileFilter</c>）。
/// </summary>
public sealed record SftpListingOptions(
    bool ShowHidden = false,
    SftpSortMode Sort = SftpSortMode.Name,
    bool Descending = false,
    string Filter = "");

/// <summary>筛选+排序结果；<see cref="Total"/> 用于状态栏的 <c>n / m</c>。</summary>
public sealed record SftpListingView(IReadOnlyList<RemoteEntry> Entries, int Total);

/// <summary>
/// 纯函数视图层：筛选、隐藏开关、排序。零 I/O、零 MAUI，可完全单测。
/// <para>
/// 为什么"排序在本地"而不是再列一次目录：<c>RemoteFiles.ListAsync</c> 的次序是固定的
/// （目录优先 + 名称，<c>RemoteFiles.cs:34</c>），切换排序键不该再付一次 40 s 上限的往返。
/// </para>
/// </summary>
public static class SftpDirectoryListing
{
    public static SftpListingView Apply(IReadOnlyList<RemoteEntry> entries, SftpListingOptions options)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(options);

        string filter = options.Filter?.Trim() ?? string.Empty;
        var filtered = new List<RemoteEntry>(entries.Count);
        foreach (RemoteEntry entry in entries)
        {
            if (!options.ShowHidden && SftpPathPolicy.IsHidden(entry.Name)) continue;
            if (filter.Length > 0 && !entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            filtered.Add(entry);
        }

        filtered.Sort(new Comparer(options.Sort, options.Descending));
        return new SftpListingView(filtered.ToArray(), filtered.Count);
    }

    private sealed class Comparer(SftpSortMode sort, bool descending) : IComparer<RemoteEntry>
    {
        private readonly int direction = descending ? -1 : 1;

        public int Compare(RemoteEntry? left, RemoteEntry? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;

            // 目录恒在前（与 RemoteFiles.ListAsync 的 OrderByDescending(Directory) 一致）。
            if (left.Directory != right.Directory) return left.Directory ? -1 : 1;

            int primary = sort switch
            {
                SftpSortMode.Size => left.Size.CompareTo(right.Size),
                SftpSortMode.Modified => left.ModifiedUtc.CompareTo(right.ModifiedUtc),
                _ => 0,
            };
            if (primary != 0) return primary * direction;

            // 次序键始终按名称升序（否则同尺寸项目的相对位置会随排序方向乱跳）。
            return string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
