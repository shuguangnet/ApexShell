using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.FilesChecks;

/// <summary>
/// SFTP 通道替身：把 <see cref="ISftpFileSession"/> 的每个成员做成可编程钩子，
/// 从而在没有 SSH 服务器的 <c>net10.0</c> 环境下断言面板行为。
/// </summary>
internal sealed class FakeFileSession(string home = "/home/u") : ISftpFileSession
{
    public string Home { get; set; } = home;

    public bool Disposed { get; private set; }

    public List<string> Listed { get; } = [];

    public List<string> Created { get; } = [];

    public List<(string Path, bool Directory)> Removed { get; } = [];

    public List<(string Current, string Updated)> Renamed { get; } = [];

    public List<(string Path, string Digits)> Modes { get; } = [];

    public List<TransferPlan> Transfers { get; } = [];

    public List<TransferPlan> Discards { get; } = [];

    public int OpenTextCalls { get; private set; }

    public int SaveTextCalls { get; private set; }

    public int TransferInFlight { get; private set; }

    public int MaxTransferConcurrency { get; private set; }

    public RemoteEntry[] Entries { get; set; } = [];

    public HashSet<string> Existing { get; } = new(StringComparer.Ordinal);

    /// <summary>非 <c>null</c> 时接管 <c>ListAsync</c>（用于超时/串行断言）。</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<RemoteEntry>>>? ListHandler { get; set; }

    public Func<bool, string, string, CancellationToken, Task<IReadOnlyList<TransferPlan>>>? PlanHandler { get; set; }

    public Func<TransferPlan, IProgress<long>?, CancellationToken, Task>? TransferHandler { get; set; }

    /// <summary>被 <c>ListAsync</c> 唤醒的次数（宿主可用它做"已经进入远端读取"的同步点）。</summary>
    public TaskCompletionSource ListedOnce { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken)
    {
        Listed.Add(path);
        if (!ListedOnce.Task.IsCompleted) ListedOnce.TrySetResult();
        if (ListHandler is not null) return await ListHandler(path, cancellationToken).ConfigureAwait(false);
        return Entries;
    }

    public async Task<IReadOnlyList<TransferPlan>> PlanAsync(bool upload, string local, string remote,
        CancellationToken cancellationToken)
    {
        if (PlanHandler is not null)
            return await PlanHandler(upload, local, remote, cancellationToken).ConfigureAwait(false);

        bool replace = Existing.Contains(remote);
        long size = upload ? new FileInfo(local).Length : SizeOf(remote);
        long modified = upload
            ? File.GetLastWriteTimeUtc(local).Ticks
            : new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        return
        [
            new TransferPlan(Guid.NewGuid(), upload, local, remote, false, size, modified,
                replace ? 0L : null, replace ? 0L : null)
        ];
    }

    public async Task TransferAsync(TransferPlan plan, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        Transfers.Add(plan);
        TransferInFlight++;
        MaxTransferConcurrency = Math.Max(MaxTransferConcurrency, TransferInFlight);
        try
        {
            if (TransferHandler is not null)
            {
                await TransferHandler(plan, progress, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (plan.Upload)
            {
                // 上传方向：Core 只读本地文件；替身报告 4 次进度即可。
                for (int step = 1; step <= 4; step++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(plan.Size * step / 4);
                }
                return;
            }

            // 下载方向：Core 的 TransferAsync 会把 partial 移动成 plan.Local，替身直接造出文件。
            byte[] content = new byte[plan.Size];
            for (int index = 0; index < content.Length; index++) content[index] = (byte)('a' + index % 26);
            await File.WriteAllBytesAsync(plan.Local, content, cancellationToken).ConfigureAwait(false);
            progress?.Report(plan.Size);
        }
        finally
        {
            TransferInFlight--;
        }
    }

    public Task DiscardPartialAsync(TransferPlan plan, CancellationToken cancellationToken)
    {
        Discards.Add(plan);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(Existing.Contains(path) || Entries.Any(x => x.Path == path));

    public Task CreateEmptyAsync(string path, CancellationToken cancellationToken)
    {
        Created.Add(path);
        return Task.CompletedTask;
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        Created.Add(path);
        return Task.CompletedTask;
    }

    public Task RenameAsync(string current, string updated, CancellationToken cancellationToken)
    {
        Renamed.Add((current, updated));
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string path, bool directory, CancellationToken cancellationToken)
    {
        if (FailedRemovals.Remove(path)) throw new IOException("目录不为空。");
        Removed.Add((path, directory));
        return Task.CompletedTask;
    }

    /// <summary>这些路径的删除会失败（用于"非空目录"用例）。</summary>
    public HashSet<string> FailedRemovals { get; } = new(StringComparer.Ordinal);

    public Task SetModeAsync(string path, string digits, CancellationToken cancellationToken)
    {
        Modes.Add((path, digits));
        return Task.CompletedTask;
    }

    public Task<RemoteDocument> OpenTextAsync(string path, string fallback, CancellationToken cancellationToken)
    {
        OpenTextCalls++;
        if (OpenTextError is not null) throw OpenTextError;
        return Task.FromResult(Document);
    }

    public Task<RemoteDocument> SaveTextAsync(RemoteDocument document, string text, CancellationToken cancellationToken)
    {
        SaveTextCalls++;
        if (SaveTextError is not null) throw SaveTextError;
        return Task.FromResult(document with { Text = text });
    }

    public Exception? OpenTextError { get; set; }

    public Exception? SaveTextError { get; set; }

    public RemoteDocument Document { get; set; } = new(
        "/home/u/notes.txt", "hello", "00FF", new UTF8Encoding(false, true), 0, "\n");

    private long SizeOf(string remote) => Entries.FirstOrDefault(x => x.Path == remote)?.Size ?? 0;

    public void Dispose() => Disposed = true;

    internal static RemoteEntry File(string path, long size = 0) =>
        new(Path.GetFileName(path), path, false, false, size, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    internal static RemoteEntry Folder(string path) =>
        new(Path.GetFileName(path), path, true, false, 0, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    internal static RemoteEntry Link(string path) =>
        new(Path.GetFileName(path), path, false, true, 0, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
}

/// <summary>会话容器替身：计数打开次数，并可注入打开失败。</summary>
internal sealed class FakeSessions(string tabId, ISftpFileSession session) : ISftpTabSessions
{
    public string TabId { get; } = tabId;

    public ISftpFileSession? Control { get; private set; }

    public ISftpFileSession? Transfer { get; private set; }

    public bool IsOpen => Control is not null;

    public int ControlOpens { get; private set; }

    public int TransferOpens { get; private set; }

    public int TransferDrops { get; private set; }

    public ISftpFileSession Session { get; } = session;

    /// <summary>非 <c>null</c> 时 <c>GetControlAsync</c> 抛它（凭据缺失/终端未连接）。</summary>
    public Exception? ControlError { get; set; }

    public Func<ISftpFileSession, ISftpFileSession>? TransferFactory { get; set; }

    public Task<ISftpFileSession> GetControlAsync(CancellationToken cancellationToken)
    {
        if (Control is not null) return Task.FromResult(Control);
        if (ControlError is not null) throw ControlError;
        ControlOpens++;
        Control = Session;
        return Task.FromResult(Control);
    }

    public Task<ISftpFileSession> EnsureTransferAsync(CancellationToken cancellationToken)
    {
        if (Transfer is not null) return Task.FromResult(Transfer);
        TransferOpens++;
        Transfer = TransferFactory?.Invoke(Session) ?? Session;
        return Task.FromResult(Transfer);
    }

    public void DropTransfer()
    {
        if (Transfer is null) return;
        TransferDrops++;
        Transfer.Dispose();
        Transfer = null;
    }

    public int ControlDrops { get; private set; }

    public void DropControl()
    {
        if (Control is null) return;
        ControlDrops++;
        Control.Dispose();
        Control = null;
    }
}

/// <summary>记录导航来源与路径的回报器（断言"Terminal 不反向注入"）。</summary>
internal sealed class RecordingReporter : ISftpNavigationReporter
{
    public List<(string TabId, string Path)> User { get; } = [];

    public List<(string TabId, string? Path)> Terminal { get; } = [];

    public Exception? Error { get; set; }

    public Task OnNavigatedByUserAsync(string tabId, string path, CancellationToken cancellationToken)
    {
        if (Error is not null) throw Error;
        User.Add((tabId, path));
        return Task.CompletedTask;
    }

    public void OnNavigatedByTerminal(string tabId, string? path)
    {
        if (Error is not null) throw Error;
        Terminal.Add((tabId, path));
    }
}

/// <summary>来源替身：内存字节。</summary>
internal sealed class FakeSource(string name, byte[] content) : IFileSource
{
    public string DisplayName => name;

    public long? Length { get; init; } = content.Length;

    public int Opens { get; private set; }

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken)
    {
        Opens++;
        return Task.FromResult<Stream>(new MemoryStream(content, writable: false));
    }
}

/// <summary>目标替身：写进 <see cref="Written"/>。</summary>
internal sealed class FakeDestination(string name) : IFileDestination
{
    public string DisplayName => name;

    public MemoryStream Written { get; } = new();

    public Exception? Error { get; set; }

    public Task<Stream> OpenWriteAsync(CancellationToken cancellationToken)
    {
        if (Error is not null) throw Error;
        return Task.FromResult<Stream>(new NonClosingStream(Written));
    }

    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    }
}

/// <summary>延迟导出目标替身（iOS 的 UIDocumentPicker 导出模式）。</summary>
internal sealed class FakeExportTarget : ISftpExportTarget
{
    public bool Result { get; set; } = true;

    public Exception? Error { get; set; }

    public List<string> Names { get; } = [];

    public List<string> Paths { get; } = [];

    public Task<bool> ExportAsync(string stagedPath, string suggestedName, CancellationToken cancellationToken)
    {
        Names.Add(suggestedName);
        Paths.Add(stagedPath);
        if (Error is not null) throw Error;
        return Task.FromResult(Result);
    }
}

/// <summary>可用空间替身。</summary>
internal sealed class FakeSpace(long? available) : IFreeSpaceProbe
{
    public long? AvailableBytes(string directory) => available;
}

/// <summary>
/// 暂存替身：**真的**在临时目录里落盘（这样 <see cref="SftpStagingJanitor"/> 与
/// <see cref="MobilePathPolicy.ValidateStagingPath"/> 的路径约束都能被真实验证），
/// 并记录每一次 Release。
/// </summary>
internal sealed class FakeStaging : IFileStaging
{
    public FakeStaging()
    {
        Root = Path.Combine(Path.GetTempPath(), "apex-t8-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public long MaxSingleFileBytes { get; init; } = 512L * 1024 * 1024;

    public string Root { get; }

    public List<StagedFile> Staged { get; } = [];

    public List<string> Released { get; } = [];

    public List<string> Reserved { get; } = [];

    public int StageCalls => Staged.Count;

    public Task<StagedFile> StageAsync(IFileSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Mint(string.Empty);
        using (Stream input = source.OpenReadAsync(cancellationToken).GetAwaiter().GetResult())
        using (var output = File.Create(path))
            input.CopyTo(output);
        var staged = new StagedFile(path, new FileInfo(path).Length, source.DisplayName);
        Staged.Add(staged);
        return Task.FromResult(staged);
    }

    public Task<string> ReserveAsync(string extension, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Mint(extension);
        Reserved.Add(path);
        return Task.FromResult(path);
    }

    public Task CommitAsync(IFileDestination destination, string stagedPath, CancellationToken cancellationToken)
    {
        using (var input = File.OpenRead(stagedPath))
        using (Stream output = destination.OpenWriteAsync(cancellationToken).GetAwaiter().GetResult())
            input.CopyTo(output);
        File.Delete(stagedPath);
        return Task.CompletedTask;
    }

    public void Release(string stagedPath)
    {
        Released.Add(stagedPath);
        try { if (File.Exists(stagedPath)) File.Delete(stagedPath); }
        catch (IOException) { }
    }

    public StagingPurgeResult Purge(DateTimeOffset? olderThan = null) => new(0, 0, 0);

    public StagingUsage Measure() => new(0, 0);

    /// <summary>与 T3 的命名模式同形：19 位 ticks + '-' + 32 位 hex + 可选扩展名。</summary>
    private string Mint(string extension) =>
        Path.Combine(Root, $"{DateTimeOffset.UtcNow.UtcTicks:D19}-{Guid.NewGuid():N}{extension}");

    public void Cleanup()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
    }
}
