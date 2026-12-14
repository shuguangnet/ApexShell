using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 移动端 SFTP 传输队列：**复用 Core 的 <c>PlanAsync</c> / <c>TransferAsync</c> /
/// <c>DiscardPartialAsync</c>**，自己只负责三件 Core 不管的事：
/// <para>
/// <list type="number">
/// <item>暂存与释放：上传先把 <see cref="IFileSource"/> 复制成 App 私有暂存文件
///       （<see cref="IFileStaging.StageAsync"/>），下载先 <see cref="IFileStaging.ReserveAsync"/>
///       一个私有路径，结束后**成对释放**（<see cref="IFileStaging.Release"/>，幂等）。</item>
/// <item>冲突策略：覆盖 / 跳过 / 改名（桌面在 <c>SessionPane.Files.cs:332-350</c> 用对话框决定）。</item>
/// <item>状态机与节流进度：排队 / 传输中 / 完成 / 取消 / 失败 + <see cref="SftpTransferItem.Updated"/>。</item>
/// </list>
/// </para>
/// <para>
/// **不做**（越界即错）：
/// <list type="bullet">
/// <item>不做跨进程持久化（桌面的 <c>TransferJournal</c> 加密写盘，<c>src/App/TransferQueue.cs:56-140</c>）；
///       移动端首版的队列只在内存，App 被系统回收后不再恢复——这是 T10 的范围。</item>
/// <item>不做目录递归（Core 的 <c>PlanAsync</c> 下载方向用 <c>LocalChild</c> 生成 Windows 口径的
///       本地名，<c>RemoteFiles.Transfers.cs:23-36</c>，在移动端会拒绝合法 Linux 名，T3 §4.1 已记为后续项）。</item>
/// <item>不做 Linux 监控 / 终端渲染（T9 / T5）。</item>
/// </list>
/// </para>
/// <para>
/// 宿主每 50–100 ms 或每次入队后调用 <see cref="PumpAsync"/>（与 T7 的 <c>PumpAsync</c> 同一模式：
/// 不内置计时器，测试用 await 驱动，结果可断言）。
/// </para>
/// </summary>
public sealed class SftpTransferQueue(
    ISftpTabSessions sessions,
    IFileStaging staging,
    IFreeSpaceProbe? space = null,
    ILocalPathPolicy? policy = null,
    ITransferKeepAlive? keepAlive = null) : IDisposable
{
    /// <summary>T3 的 <c>PrivateDirectoryStaging.DefaultReserveBytes</c> 同口径：下载前留 64 MB 余量。</summary>
    public const long StagingHeadroomBytes = 64L * 1024 * 1024;

    private readonly List<SftpTransferItem> items = [];
    /// <summary>UI 线程增删 + 泵线程遍历：所有对 <c>items</c> 的访问都必须持锁（锁内不做 I/O、不 Invoke 事件）。</summary>
    private readonly object itemsGate = new();
    private readonly object currentGate = new();
    private CancellationTokenSource? current;
    /// <summary>泵的互斥：UI 线程（入队后立即泵）与宿主循环会并发调用 <see cref="PumpAsync"/>。</summary>
    private int pumping;
    private int disposed;

    public ISftpTabSessions Sessions { get; } = sessions ?? throw new ArgumentNullException(nameof(sessions));

    public IFileStaging Staging { get; } = staging ?? throw new ArgumentNullException(nameof(staging));

    /// <summary>队列快照（按入队顺序）。</summary>
    public IReadOnlyList<SftpTransferItem> Items
    {
        get { lock (itemsGate) return items.ToArray(); }
    }

    /// <summary>有新任务入队（UI 绑定列表用）。</summary>
    public event Action<SftpTransferItem>? Added;

    /// <summary>因切到后台被中止的任务（iOS 由页面调用 <see cref="AbortForBackground"/> 后提示）。</summary>
    public event Action<SftpTransferItem>? InterruptedByBackground;

    /// <summary>
    /// 下载已落到暂存、等待导出到用户目标（仅当入队时 <c>destination</c> 为 <c>null</c>，即 iOS 流程）。
    /// 页面必须在导出成功/失败后分别调用 <see cref="CompleteExport"/> / <see cref="AbortExport"/>，
    /// 否则暂存文件会留到下次冷启动清扫。
    /// </summary>
    public event Action<SftpTransferItem>? ReadyToExport;

    /// <summary>仍有排队/传输中的任务数（标签栏角标）。</summary>
    public int PendingCount
    {
        get
        {
            lock (itemsGate)
                return items.Count(x => x.State is SftpTransferState.Queued or SftpTransferState.Running);
        }
    }

    /// <summary>
    /// 上传：把来源复制到私有暂存，再交给 Core 的 <c>PlanAsync(upload: true, …)</c> 与
    /// <c>TransferAsync</c>。**同名策略**：
    /// <list type="bullet">
    /// <item><see cref="SftpConflictPolicy.Ask"/> 且远端已存在 → 抛 <see cref="SftpConflictDetectedException"/>
    ///       （**此时尚未暂存**，不会泄漏大文件副本）；</item>
    /// <item><see cref="SftpConflictPolicy.Skip"/> 且远端已存在 → 返回 <c>Canceled(PolicySkipped)</c> 项，不发起传输；</item>
    /// <item><see cref="SftpConflictPolicy.Rename"/> → 依次尝试 <c>name (1).ext</c>…；</item>
    /// <item><see cref="SftpConflictPolicy.Overwrite"/> → 保留 Core 的 <c>Replace=true</c>（权限保留 + 原子替换）。</item>
    /// </list>
    /// </summary>
    public async Task<SftpTransferItem> EnqueueUploadAsync(
        IFileSource source,
        string remoteDirectory,
        string? remoteName,
        SftpConflictPolicy policy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThrowIfDisposed();
        string name = remoteName ?? source.DisplayName;
        SftpPathPolicy.EnsureValidName(name);
        string remote = SftpPathPolicy.Child(remoteDirectory, name);

        ISftpFileSession session = await Sessions.EnsureTransferAsync(cancellationToken).ConfigureAwait(false);
        bool exists = await session.ExistsAsync(remote, cancellationToken).ConfigureAwait(false);
        if (exists && policy == SftpConflictPolicy.Ask)
            throw new SftpConflictDetectedException(remote);
        if (exists && policy == SftpConflictPolicy.Skip) return Track(Skipped(SftpTransferDirection.Upload, name, remote, source.Length ?? 0));

        StagedFile staged = await Staging.StageAsync(source, cancellationToken).ConfigureAwait(false);
        bool tracked = false;
        try
        {
            if (policy == SftpConflictPolicy.Rename)
            {
                TransferPlan probe = await PlanUploadAsync(session, staged, remote, cancellationToken).ConfigureAwait(false);
                if (probe.Replace) remote = await FreeNameAsync(session, remote, cancellationToken).ConfigureAwait(false);
            }

            TransferPlan plan = await PlanUploadAsync(session, staged, remote, cancellationToken).ConfigureAwait(false);
            VerifyPolicy(plan.Replace, policy, remote);
            SftpTransferItem item = new(SftpTransferDirection.Upload, name, remote, staged.Path, plan.Size, plan, null);
            tracked = true;
            return Track(item);
        }
        finally
        {
            if (!tracked) Staging.Release(staged.Path);
        }
    }

    /// <summary>
    /// 下载：**先**由 UI 让用户选好目标（Android SAF <c>ACTION_CREATE_DOCUMENT</c> / iOS
    /// <c>UIDocumentPicker</c>），再暂存下载，成功后 <see cref="IFileStaging.CommitAsync"/>
    /// 提交到目标并删掉暂存；失败/取消只删暂存，**绝不留明文**。
    /// </summary>
    public async Task<SftpTransferItem> EnqueueDownloadAsync(
        RemoteEntry entry,
        IFileDestination? destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ThrowIfDisposed();
        if (entry.Directory) throw new IOException("首版不支持整目录下载，请进入目录后逐个选择文件。");
        if (entry.SymbolicLink) throw new IOException("请打开链接的实际目标文件。");
        if (entry.Size > Staging.MaxSingleFileBytes)
            throw new StagingLimitException(Staging.MaxSingleFileBytes, entry.Size);
        EnsureSpace(entry.Size);

        string name = entry.Name;
        string staged = await Staging.ReserveAsync(SftpPathPolicy.StagingExtension(entry.Name), cancellationToken)
            .ConfigureAwait(false);
        bool tracked = false;
        try
        {
            ISftpFileSession session = await Sessions.EnsureTransferAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<TransferPlan> plans = await session
                .PlanAsync(upload: false, staged, entry.Path, cancellationToken).ConfigureAwait(false);
            if (plans.Count != 1 || plans[0].Directory) throw new IOException("只能下载单个文件。");
            TransferPlan plan = plans[0];
            if (plan.Size > Staging.MaxSingleFileBytes)
                throw new StagingLimitException(Staging.MaxSingleFileBytes, plan.Size);

            SftpTransferItem item = new(SftpTransferDirection.Download, name, entry.Path, staged, plan.Size, plan, destination);
            tracked = true;
            return Track(item);
        }
        finally
        {
            if (!tracked) Staging.Release(staged);
        }
    }

    /// <summary>
    /// 推进队列：一次只跑一条（每个标签一条传输通道、Core 内部还有一把 <c>gate</c>）。
    /// 返回本次开始执行的任务数。**不吞异常**：任务失败体现在 <see cref="SftpTransferState.Failed"/>，
    /// 泵本身只可能因调用方取消或释放而抛。
    /// </summary>
    public async Task<int> PumpAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        // 0/1 原子抢占：两个线程同时 PumpAsync 时只有一个真正跑任务，
        // 否则"单任务串行"会被击穿（Core 的 gate 虽然串行化 I/O，但状态机会乱）。
        if (Interlocked.CompareExchange(ref pumping, 1, 0) != 0) return 0;
        int started = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SftpTransferItem? next;
                lock (itemsGate) next = items.FirstOrDefault(x => x.State == SftpTransferState.Queued);
                if (next is null) break;
                started++;
                await RunAsync(next, cancellationToken).ConfigureAwait(false);
                // 导出广播放在泵里、锁外：页面可能同步弹系统选择器。
                if (next.AwaitingExport) ReadyToExport?.Invoke(next);
            }
        }
        finally
        {
            Volatile.Write(ref pumping, 0);
            if (started > 0 && keepAlive is { Supported: true })
            {
                try { await keepAlive.EndAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or InvalidOperationException) { }
            }
        }
        return started;
    }

    private async Task RunAsync(SftpTransferItem item, CancellationToken cancellationToken)
    {
        using CancellationTokenSource work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (currentGate) current = work;

        ISftpFileSession? session = null;
        TransferPlan? plan = item.Plan;
        bool keepStaged = false;
        try
        {
            item.MarkRunning();
            if (keepAlive is { Supported: true } && PendingCount > 0)
                await keepAlive.BeginAsync(item.DisplayName, PendingCount, work.Token).ConfigureAwait(false);

            if (StagedOf(item) is { } staged && policy is not null) policy.ValidateStagingPath(staged, Staging.Root);

            session = await Sessions.EnsureTransferAsync(work.Token).ConfigureAwait(false);
            if (plan is null) throw new IOException("传输计划缺失。");

            await session.TransferAsync(plan, new ProgressRelay(item.ReportProgress), work.Token).ConfigureAwait(false);
            if (item.Direction == SftpTransferDirection.Download)
            {
                if (item.StagedPath is null) throw new IOException("缺少下载暂存路径。");
                if (item.Destination is { } destination)
                {
                    await Staging.CommitAsync(destination, item.StagedPath, work.Token).ConfigureAwait(false);
                }
                else
                {
                    // iOS：先把字节安全落在私有暂存，再由页面用 UIDocumentPicker 导出。
                    item.MarkAwaitingExport();
                    keepStaged = true;
                }
            }
            item.MarkCompleted();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            await DiscardPartialAsync(session, plan).ConfigureAwait(false);
            item.MarkCanceled(item.PendingCancel ?? (
                cancellationToken.IsCancellationRequested ? SftpTransferCancelReason.Disconnected : SftpTransferCancelReason.User));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await DiscardPartialAsync(session, plan).ConfigureAwait(false);
            item.MarkFailed(error.Message);
        }
        finally
        {
            // 成对释放：上传的暂存源、下载的中转文件都在这里删；
            // 下载成功时 CommitAsync 已经删过，Release 对不存在的文件是幂等的。
            if (!keepStaged && item.StagedPath is { } stagedPath) Staging.Release(stagedPath);

            lock (currentGate) current = null;
            work.Dispose();
        }
    }

    /// <summary>
    /// 执行延迟导出（iOS）：把暂存交给 <paramref name="target"/>，无论成功/取消都**释放暂存**。
    /// 返回是否导出成功；被取消/失败时任务标为"已取消（未导出）"。
    /// </summary>
    public async Task<bool> ExportStagedAsync(
        SftpTransferItem item,
        ISftpExportTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(target);
        if (!item.AwaitingExport || item.StagedPath is not { } staged) return false;

        bool exported;
        try
        {
            exported = await target.ExportAsync(staged, item.DisplayName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            exported = false;
        }

        if (exported) CompleteExport(item);
        else AbortExport(item);
        return exported;
    }

    /// <summary>导出成功：释放暂存并标记 <see cref="SftpTransferItem.Exported"/>。</summary>
    public void CompleteExport(SftpTransferItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!item.AwaitingExport) return;
        if (item.StagedPath is { } staged) Staging.Release(staged);
        item.MarkExported();
    }

    /// <summary>导出失败/用户取消：释放暂存（绝不在 App 私有目录留明文）。</summary>
    public void AbortExport(SftpTransferItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!item.AwaitingExport) return;
        if (item.StagedPath is { } staged) Staging.Release(staged);
        item.MarkExportAborted();
    }

    /// <summary>取出任务的暂存路径（上传源 / 下载中转）。</summary>
    private static string? StagedOf(SftpTransferItem item) => item.StagedPath;

    /// <summary>用户取消。排队中的立即取消（不产生 I/O）；传输中的请求取消，由泵在 catch 里收尾。</summary>
    public void Cancel(SftpTransferItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.AwaitingExport)
        {
            ReleaseAwaitingExport(item);
            return;
        }
        if (item.State == SftpTransferState.Queued)
        {
            item.MarkCanceled(SftpTransferCancelReason.User);
            if (item.StagedPath is { } path) Staging.Release(path);
            return;
        }
        if (item.State != SftpTransferState.Running) return;
        item.PendingCancel = SftpTransferCancelReason.User;
        CancelCurrent();
    }

    /// <summary>
    /// iOS 切后台：取消正在传输与排队中的任务，并置 <see cref="SftpTransferCancelReason.Background"/>
    /// 供 UI 提示"返回后需重新加入队列"。（Android 首版也调用：没有前台服务时进程同样可能被杀；
    /// T10 的 <see cref="ITransferKeepAlive"/> 落地后这里改为"仅在保活不可用时中止"。）
    /// </summary>
    public int AbortForBackground()
    {
        int touched = 0;
        SftpTransferItem[] snapshot;
        lock (itemsGate) snapshot = items.ToArray();
        foreach (SftpTransferItem item in snapshot)
        {
            if (item.AwaitingExport)
            {
                ReleaseAwaitingExport(item);
                touched++;
            }
            else if (item.State == SftpTransferState.Queued)
            {
                item.MarkCanceled(SftpTransferCancelReason.Background);
                if (item.StagedPath is { } path) Staging.Release(path);
                InterruptedByBackground?.Invoke(item);
                touched++;
            }
            else if (item.State == SftpTransferState.Running)
            {
                item.PendingCancel = SftpTransferCancelReason.Background;
                touched++;
            }
        }
        if (touched > 0) CancelCurrent();
        return touched;
    }

    /// <summary>SFTP 断开 / 标签关闭：把未完成任务标记为 <see cref="SftpTransferCancelReason.Disconnected"/>。</summary>
    public int AbortForDisconnect()
    {
        int touched = 0;
        SftpTransferItem[] snapshot;
        lock (itemsGate) snapshot = items.ToArray();
        foreach (SftpTransferItem item in snapshot)
        {
            if (item.AwaitingExport)
            {
                ReleaseAwaitingExport(item);
                touched++;
            }
            else if (item.State == SftpTransferState.Queued)
            {
                item.MarkCanceled(SftpTransferCancelReason.Disconnected);
                if (item.StagedPath is { } path) Staging.Release(path);
                touched++;
            }
            else if (item.State == SftpTransferState.Running)
            {
                item.PendingCancel = SftpTransferCancelReason.Disconnected;
                touched++;
            }
        }
        if (touched > 0) CancelCurrent();
        return touched;
    }

    /// <summary>清除已结束的记录。</summary>
    public int ClearFinished()
    {
        lock (itemsGate)
            return items.RemoveAll(x => x.State is SftpTransferState.Completed or SftpTransferState.Canceled
                or SftpTransferState.Failed);
    }

    private void ReleaseAwaitingExport(SftpTransferItem item)
    {
        if (item.StagedPath is { } path) Staging.Release(path);
        item.MarkExportAborted();
    }

    private void CancelCurrent()
    {
        CancellationTokenSource? running;
        lock (currentGate) running = current;
        if (running is null) return;
        try { running.Cancel(); }
        catch (ObjectDisposedException) { /* 泵已收尾 */ }
    }

    private SftpTransferItem Track(SftpTransferItem item)
    {
        lock (itemsGate) items.Add(item);
        // 事件在锁外触发：订阅方（MAUI 列表）可能同步回读 Items/PendingCount。
        Added?.Invoke(item);
        return item;
    }

    private static SftpTransferItem Skipped(SftpTransferDirection direction, string name, string remote, long size)
    {
        SftpTransferItem item = new(direction, name, remote, null, size, null, null);
        item.MarkCanceled(SftpTransferCancelReason.PolicySkipped);
        return item;
    }

    private static async Task<TransferPlan> PlanUploadAsync(
        ISftpFileSession session,
        StagedFile staged,
        string remote,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<TransferPlan> plans = await session
            .PlanAsync(upload: true, staged.Path, remote, cancellationToken).ConfigureAwait(false);
        if (plans.Count != 1 || plans[0].Directory) throw new IOException("只能上传单个文件。");
        return plans[0];
    }

    private static void VerifyPolicy(bool replace, SftpConflictPolicy policy, string remote)
    {
        if (!replace) return;
        if (policy is SftpConflictPolicy.Overwrite or SftpConflictPolicy.Rename) return;
        // Ask 已在暂存前拦截；Skip 已提前返回。走到这里说明远端在两次检查之间变了。
        throw new SftpConflictDetectedException(remote);
    }

    /// <summary>生成不与远端冲突的名字：<c>stem (n)ext</c>，只查询存在性，不改远端。</summary>
    private static async Task<string> FreeNameAsync(ISftpFileSession session, string remote, CancellationToken cancellationToken)
    {
        string directory = RemoteFiles.Parent(remote);
        string name = Path.GetFileName(remote);
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        for (int index = 1; index <= 999; index++)
        {
            string candidate = RemoteFiles.Combine(directory, $"{stem} ({index}){extension}");
            if (!await session.ExistsAsync(candidate, cancellationToken).ConfigureAwait(false)) return candidate;
        }
        throw new IOException("同名文件过多，请先手动重命名。");
    }

    private void EnsureSpace(long required)
    {
        long? available = space?.AvailableBytes(Staging.Root);
        if (available is null) return;   // 平台探测失败：只做单文件上限检查（T3 的降级口径）
        if (required + StagingHeadroomBytes > available.Value)
            throw new StagingSpaceException(required + StagingHeadroomBytes, available.Value);
    }

    private static async Task DiscardPartialAsync(ISftpFileSession? session, TransferPlan? plan)
    {
        if (session is null || plan is null) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await session.DiscardPartialAsync(plan, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException
                                      or InvalidOperationException or ObjectDisposedException)
        {
            // 部分文件清理失败不影响任务状态：SftpStagingJanitor 会在下次启动清扫。
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        AbortForDisconnect();
        lock (itemsGate) items.Clear();
    }

    /// <summary>把 Core 的 <see cref="IProgress{T}"/> 直连到节流器（不捕获 SynchronizationContext）。</summary>
    private sealed class ProgressRelay(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
