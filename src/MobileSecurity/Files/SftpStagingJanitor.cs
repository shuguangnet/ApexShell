namespace ApexShell.Mobile.Security;

/// <summary>
/// 清扫 Core 在**本地**留下的 <c>.partial</c> 残片。
/// <para>
/// 为什么需要它：<c>TransferPlan.Partial</c> 在下载方向是
/// <c>Path.Combine(Path.GetDirectoryName(Local)!, $".ssh-workbench-{Id:N}.partial")</c>
/// （<c>RemoteFiles.Transfers.cs:9-11</c>）。当 <see cref="IFileStaging.Root"/> 就是
/// <c>Path.GetDirectoryName(Local)</c>（下载中转的常规形态）时，这个残片会落在暂存根目录，
/// 但它的名字**不匹配** T3 的 <c>PrivateDirectoryStaging.OwnedName</c>
/// （<c>^[0-9]{19}-[0-9a-f]{32}(\.[a-z0-9]{1,8})?$</c>，T3 §4.3），于是
/// <see cref="IFileStaging.Purge"/> 会把它当"别人的文件"保留（`kept++`），
/// <see cref="IFileStaging.Release"/> 也会静默拒绝删除（<c>IsOwnedPath</c> 为假）。
/// 结论：进程被杀/连接断开导致的残片只能由本类按**窄模式**清理，**不改 T3**。
/// </para>
/// <para>
/// 安全边界（三条，缺一不可）：
/// <list type="number">
/// <item>只枚举暂存根目录的**直接子文件**（不递归、不跟随链接——与 T3 的
///       <c>info.Attributes.HasFlag(FileAttributes.ReparsePoint)</c> 判定同口径）；</item>
/// <item>只删名字**严格**等于 <c>.ssh-workbench-</c> + 32 位小写十六进制 + <c>.partial</c> 的文件；</item>
/// <item>只删早于阈值的（默认 24 小时），避免与正在进行的传输抢文件。</item>
/// </list>
/// </para>
/// </summary>
public sealed class SftpStagingJanitor(IFileStaging staging)
{
    /// <summary>与 Core 临时文件前缀同源（<c>RemoteFiles.Transfers.cs:10-11</c>、<c>RemoteFiles.Editing.cs:77</c>）。</summary>
    public const string PartialPrefix = ".ssh-workbench-";

    public const string PartialSuffix = ".partial";

    /// <summary>默认只清理 24 小时前的残片。</summary>
    public static readonly TimeSpan DefaultAge = TimeSpan.FromHours(24);

    public IFileStaging Staging { get; } = staging ?? throw new ArgumentNullException(nameof(staging));

    /// <summary>只删 Core 的下载残片；返回删除数量。</summary>
    public int SweepPartials(DateTimeOffset? olderThan = null)
    {
        DateTimeOffset cutoff = olderThan ?? DateTimeOffset.UtcNow - DefaultAge;
        if (!Directory.Exists(Staging.Root)) return 0;

        int deleted = 0;
        foreach (FileInfo file in new DirectoryInfo(Staging.Root).EnumerateFiles())
        {
            if (!IsPartialName(file.Name)) continue;
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (new DateTimeOffset(file.LastWriteTimeUtc) > cutoff) continue;
            try
            {
                file.Delete();
                deleted++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 清不掉就下次再清：绝不因为清扫失败阻断启动。
            }
        }
        return deleted;
    }

    /// <summary>残片清扫 + T3 自己的 <see cref="IFileStaging.Purge"/>（OwnedName 文件）。</summary>
    public SftpStagingSweepResult Sweep(DateTimeOffset? olderThan = null)
    {
        int partials = SweepPartials(olderThan);
        StagingPurgeResult purged = Staging.Purge(olderThan);
        return new SftpStagingSweepResult(partials, purged);
    }

    /// <summary>名字是否严格匹配 Core 的下载残片模式。</summary>
    public static bool IsPartialName(string? name)
    {
        if (name is null) return false;
        if (!name.StartsWith(PartialPrefix, StringComparison.Ordinal)) return false;
        if (!name.EndsWith(PartialSuffix, StringComparison.Ordinal)) return false;

        int start = PartialPrefix.Length;
        int length = name.Length - PartialPrefix.Length - PartialSuffix.Length;
        if (length != 32) return false;
        for (int index = start; index < start + length; index++)
        {
            char c = name[index];
            if (char.IsAsciiDigit(c) || (c >= 'a' && c <= 'f')) continue;
            return false;
        }
        return true;
    }
}

public readonly record struct SftpStagingSweepResult(int PartialsDeleted, StagingPurgeResult Staging)
{
    public bool ChangedAnything => PartialsDeleted != 0 || Staging.ChangedAnything;
}
