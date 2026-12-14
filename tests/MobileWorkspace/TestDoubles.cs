// tests/MobileWorkspace/TestDoubles.cs（新增）
using ApexShell.Mobile.Security;

/// <summary>把真实文件当作 IFileSource（模拟平台 picker 的「单次授权」）。</summary>
internal sealed class LocalFileSource(string path) : IFileSource
{
    public string DisplayName => Path.GetFileName(path);
    public long? Length => new FileInfo(path).Length;

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult<Stream>(File.OpenRead(path));
}

/// <summary>
/// 最小 IFileStaging 实现：只在测试里用。刻意不复刻 T3 的 512 MB 上限与空间预检
/// （那些由 T3 的 StagingChecks 覆盖；T4 只关心「恢复流程是否正确使用暂存」）。
/// </summary>
internal sealed class TempStaging(string root) : IFileStaging
{
    public long MaxSingleFileBytes => 512L * 1024 * 1024;
    public string Root { get; } = root;

    public async Task<StagedFile> StageAsync(IFileSource source, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        string path = Path.Combine(Root, Guid.NewGuid().ToString("N") + Path.GetExtension(source.DisplayName));
        await using (var input = await source.OpenReadAsync(cancellationToken).ConfigureAwait(false))
        await using (var output = File.Create(path))
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return new StagedFile(path, new FileInfo(path).Length, source.DisplayName);
    }

    public Task<string> ReserveAsync(string extension, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        if (!extension.StartsWith('.') || extension.Length is < 2 or > 9)
            throw new ArgumentException("扩展名不合法。", nameof(extension));
        return Task.FromResult(Path.Combine(Root, Guid.NewGuid().ToString("N") + extension));
    }

    public async Task CommitAsync(IFileDestination destination, string stagedPath, CancellationToken cancellationToken)
    {
        await using (var input = File.OpenRead(stagedPath))
        await using (var output = await destination.OpenWriteAsync(cancellationToken).ConfigureAwait(false))
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        Release(stagedPath);
    }

    public void Release(string stagedPath)
    {
        try { if (File.Exists(stagedPath)) File.Delete(stagedPath); }
        catch (IOException) { }
    }

    public StagingPurgeResult Purge(DateTimeOffset? olderThan = null)
    {
        if (!Directory.Exists(Root)) return new(0, 0, 0);
        int deleted = 0;
        long bytes = 0;
        foreach (var file in Directory.GetFiles(Root))
        {
            if (olderThan is { } cutoff && new FileInfo(file).LastWriteTimeUtc > cutoff.UtcDateTime) continue;
            bytes += new FileInfo(file).Length;
            Release(file);
            deleted++;
        }
        return new(deleted, 0, bytes);
    }

    public StagingUsage Measure()
    {
        if (!Directory.Exists(Root)) return new(0, 0);
        var files = Directory.GetFiles(Root);
        return new(files.Length, files.Sum(file => new FileInfo(file).Length));
    }
}

/// <summary>可注入故障的文件系统：第 N 次 MoveDirectory 抛 IOException。</summary>
internal sealed class FaultyFileSystem(IWorkspaceFileSystem inner, int failMoveAt) : IWorkspaceFileSystem
{
    private int moves;

    public bool DirectoryExists(string path) => inner.DirectoryExists(path);
    public bool FileExists(string path) => inner.FileExists(path);
    public void CreateDirectory(string path) => inner.CreateDirectory(path);

    public void MoveDirectory(string source, string destination)
    {
        moves++;
        if (moves == failMoveAt) throw new IOException("injected move failure");
        inner.MoveDirectory(source, destination);
    }

    public void DeleteDirectory(string path, bool recursive) => inner.DeleteDirectory(path, recursive);
    public string[] EnumerateDirectories(string path) => inner.EnumerateDirectories(path);
    public string[] EnumerateFiles(string path) => inner.EnumerateFiles(path);
    public void WriteAllTextAtomic(string path, string text) => inner.WriteAllTextAtomic(path, text);
    public string? ReadAllText(string path) => inner.ReadAllText(path);
    public void DeleteFile(string path) => inner.DeleteFile(path);
}

/// <summary>
/// 永远成功的 IKeyProtector（内存版）。用于「回滚后重试创建」的对照用例。
/// 语义与 T3 `KeyProtectorBase` 的接口契约一致：只存 / 取 / 删命名条目，不碰文件系统。
/// </summary>
internal sealed class HealthyKeyProtector : IKeyProtector
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);

    public Task<KeyAccessResult> LoadAsync(string name, bool allowBiometric, CancellationToken cancellationToken) =>
        Task.FromResult(values.TryGetValue(name, out var secret) ? KeyAccessResult.Ok(secret) : KeyAccessResult.Missing());

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        values[name] = secret;
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAsync(string name, CancellationToken cancellationToken) =>
        Task.FromResult(values.Remove(name));
}

/// <summary>
/// 在 SaveAsync 上注入失败的 IKeyProtector。专门用于验证
/// `WorkspaceGateService.SetupAsync` 的「死目录回滚」（§3.2 的阻断项修正）。
/// </summary>
internal sealed class FailingKeyProtector(bool failOnSave = true) : IKeyProtector
{
    public Task<KeyAccessResult> LoadAsync(string name, bool allowBiometric, CancellationToken cancellationToken) =>
        Task.FromResult(KeyAccessResult.Missing());

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken) =>
        failOnSave
            ? Task.FromException(new IOException("injected keystore failure"))
            : Task.CompletedTask;

    public Task<bool> RemoveAsync(string name, CancellationToken cancellationToken) => Task.FromResult(false);
}
