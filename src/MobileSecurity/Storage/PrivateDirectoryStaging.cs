// src/MobileSecurity/Storage/PrivateDirectoryStaging.cs（新增）
using System.Buffers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ApexShell.Mobile.Security;

/// <summary>
/// App 私有目录实现的受控暂存。
/// <para>
/// 目录选择：iOS <c>Library/Caches</c>、Android <c>cacheDir</c> —— 两者都**不参与系统云备份**，
/// 因此暂存里的明文用户文件不会随 iCloud/auto backup 漂移（这也是 §2.5 里把 staging 放在
/// Cache 而不是 AppData 的原因）。
/// </para>
/// </summary>
public sealed partial class PrivateDirectoryStaging : IFileStaging
{
    public const long DefaultMaxSingleFileBytes = 512L * 1024 * 1024;   // 512 MB
    public const long DefaultReserveBytes = 64L * 1024 * 1024;          // 64 MB 安全余量

    /// <summary>
    /// 自身命名模式：19 位 UTC ticks + 32 位 hex GUID + 可选扩展名。
    /// <see cref="Purge"/> 只删匹配这个模式的文件，避免误删用户/其他组件放进 Cache 的东西。
    /// </summary>
    [GeneratedRegex(@"^[0-9]{19}-[0-9a-f]{32}(\.[a-z0-9]{1,8})?$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnedName();

    private readonly IFreeSpaceProbe space;

    public PrivateDirectoryStaging(string root, IFreeSpaceProbe? space = null,
        long maxSingleFileBytes = DefaultMaxSingleFileBytes, long reserveBytes = DefaultReserveBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (maxSingleFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxSingleFileBytes));
        if (reserveBytes < 0) throw new ArgumentOutOfRangeException(nameof(reserveBytes));

        Root = Path.GetFullPath(root);
        MaxSingleFileBytes = maxSingleFileBytes;
        ReserveBytes = reserveBytes;
        this.space = space ?? new DriveFreeSpaceProbe();
    }

    public string Root { get; }
    public long MaxSingleFileBytes { get; }
    public long ReserveBytes { get; }

    public async Task<StagedFile> StageAsync(IFileSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        Directory.CreateDirectory(Root);

        // ① 声明长度先做一次预检（快失败），但绝不作为最终依据。
        EnsureCapacity(source.Length ?? 0);

        string path = Mint(null);
        bool completed = false;
        try
        {
            await using Stream input = await source.OpenReadAsync(cancellationToken).ConfigureAwait(false);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, useAsync: true))
            {
                long written = await CopyBoundedAsync(input, output, MaxSingleFileBytes, cancellationToken)
                    .ConfigureAwait(false);
                output.Flush(flushToDisk: true);   // 与 Core 的 JsonFile.Write 同口径
                completed = true;
                return new StagedFile(path, written, source.DisplayName);
            }
        }
        finally
        {
            // ③ 任何异常/取消路径都删掉自己创建的文件。
            if (!completed) TryDelete(path);
        }
    }

    public Task<string> ReserveAsync(string extension, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Root);
        EnsureCapacity(0);      // 只检查目录可写与探测可用性，不阻断（需求未知）
        string suffix = NormalizeExtension(extension);
        return Task.FromResult(Mint(suffix));
    }

    public async Task CommitAsync(IFileDestination destination, string stagedPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ValidateOwnedPath(stagedPath);

        bool delivered = false;
        try
        {
            await using var input = new FileStream(stagedPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 64 * 1024, useAsync: true);
            await using (Stream output = await destination.OpenWriteAsync(cancellationToken).ConfigureAwait(false))
            {
                await input.CopyToAsync(output, 64 * 1024, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            delivered = true;
        }
        finally
        {
            if (delivered) TryDelete(stagedPath);
        }
    }

    public void Release(string stagedPath)
    {
        if (string.IsNullOrEmpty(stagedPath)) return;
        if (!IsOwnedPath(stagedPath)) return;     // 静默拒绝删别人的文件
        TryDelete(stagedPath);
    }

    public StagingPurgeResult Purge(DateTimeOffset? olderThan = null)
    {
        if (!Directory.Exists(Root)) return new(0, 0, 0);

        int deleted = 0, kept = 0;
        long bytes = 0;
        foreach (var info in new DirectoryInfo(Root).EnumerateFiles())
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || !OwnedName().IsMatch(info.Name))
            {
                kept++;
                continue;
            }
            if (olderThan is { } cutoff && new DateTimeOffset(info.LastWriteTimeUtc) > cutoff)
            {
                kept++;
                continue;
            }
            try
            {
                long length = info.Length;
                info.Delete();
                deleted++;
                bytes += length;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { kept++; }
        }
        return new(deleted, kept, bytes);
    }

    public StagingUsage Measure()
    {
        if (!Directory.Exists(Root)) return new(0, 0);
        int files = 0;
        long bytes = 0;
        foreach (var info in new DirectoryInfo(Root).EnumerateFiles())
        {
            if (!OwnedName().IsMatch(info.Name)) continue;
            try { files++; bytes += info.Length; } catch (IOException) { }
        }
        return new(files, bytes);
    }

    /// <summary>空间预检：可用空间 − 安全余量 必须 ≥ 需求。探测失败（null）时不阻断。</summary>
    private void EnsureCapacity(long expected)
    {
        if (expected > MaxSingleFileBytes) throw new StagingLimitException(MaxSingleFileBytes, expected);
        if (expected <= 0) return;

        long? available = space.AvailableBytes(Root);
        if (available is null) return;
        if (expected + ReserveBytes > available.Value)
            throw new StagingSpaceException(expected + ReserveBytes, available.Value);
    }

    /// <summary>边写边计数：Length 撒谎也拦得住。</summary>
    private static async Task<long> CopyBoundedAsync(Stream input, Stream output, long limit,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long total = 0;
            while (true)
            {
                int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > limit) throw new StagingLimitException(limit, total);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
        }
    }

    private string Mint(string? extension)
    {
        // 时间戳前缀让 Purge 可以「按名前缀删最旧的」，GUID 保证并发不冲突。
        string name = $"{DateTimeOffset.UtcNow.UtcTicks:D19}-{Guid.NewGuid():N}{extension}";
        string path = Path.Combine(Root, name);
        ValidateOwnedPath(path);
        return path;
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension)) return string.Empty;
        if (!extension.StartsWith('.')) extension = "." + extension;
        if (extension.Length is < 2 or > 9) throw new ArgumentException("扩展名只能包含 1–8 个字符。", nameof(extension));
        foreach (char c in extension.AsSpan(1))
            if (!char.IsAsciiLetterOrDigit(c) || char.IsUpper(c))
                throw new ArgumentException("扩展名只能包含小写字母与数字。", nameof(extension));
        return extension;
    }

    /// <summary>
    /// 第四条防线：即使有人把外部路径传进来，也只接受「staging 根内 + 符合自身命名」的路径。
    /// 防路径穿越（<c>..</c>、绝对路径、符号链接）在这里一次性收口。
    /// </summary>
    private void ValidateOwnedPath(string path)
    {
        if (!IsOwnedPath(path))
            throw new StagingException("暂存路径不在受控目录内，已拒绝。");
    }

    private bool IsOwnedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        string full = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(Root, full);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        if (relative.Contains(Path.DirectorySeparatorChar) || relative.Contains(Path.AltDirectorySeparatorChar))
            return false;
        return OwnedName().IsMatch(relative);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
