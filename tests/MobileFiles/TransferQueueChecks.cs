using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.FilesChecks;

/// <summary>
/// 传输队列：暂存成对释放、冲突策略、取消/失败清理、后台中止、进度节流、单任务串行。
/// </summary>
internal static class TransferQueueChecks
{
    internal static async Task RunAsync()
    {
        await UploadStagesTransfersAndReleasesAsync().ConfigureAwait(false);
        await UploadConflictAskThrowsBeforeStagingAsync().ConfigureAwait(false);
        await UploadConflictSkipDoesNotStageAsync().ConfigureAwait(false);
        await UploadConflictRenamePicksFreeNameAsync().ConfigureAwait(false);
        await InvalidRemoteNameRejectedBeforeStagingAsync().ConfigureAwait(false);
        await DownloadReservesCommitsAndReleasesAsync().ConfigureAwait(false);
        await DeferredExportKeepsStagingAsync().ConfigureAwait(false);
        await ExportThroughTargetReleasesStagingAsync().ConfigureAwait(false);
        await DownloadOversizeAndSpaceChecksAsync().ConfigureAwait(false);
        await CancelRunningDiscardsAndReleasesAsync().ConfigureAwait(false);
        await FailureCleansStagingAndMarksFailedAsync().ConfigureAwait(false);
        await BackgroundAbortCancelsEverythingAsync().ConfigureAwait(false);
        await ProgressIsThrottledAsync().ConfigureAwait(false);
        await OneTransferAtATimeAsync().ConfigureAwait(false);
        await StagingPathOutsideRootRejectedAsync().ConfigureAwait(false);
        Harness.Pass("SftpTransferQueue");
    }

    private static (SftpTransferQueue Queue, FakeStaging Staging, FakeSessions Sessions, FakeFileSession Session) NewQueue(
        FakeFileSession? session = null,
        IFreeSpaceProbe? space = null,
        ILocalPathPolicy? policy = null)
    {
        var files = session ?? new FakeFileSession();
        var staging = new FakeStaging();
        var sessions = new FakeSessions("tab-1", files);
        var queue = new SftpTransferQueue(sessions, staging, space, policy);
        return (queue, staging, sessions, files);
    }

    private static FakeSource Source(string name, int bytes) =>
        new(name, Enumerable.Range(0, bytes).Select(static x => (byte)(x % 251)).ToArray());

    private static async Task UploadStagesTransfersAndReleasesAsync()
    {
        var (queue, staging, sessions, session) = NewQueue();
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(
                Source("notes.txt", 4096), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);
            Harness.Equal(SftpTransferState.Queued, item.State, "入队后状态是 Queued");
            Harness.Equal("notes.txt", item.DisplayName, "展示名是远端名");
            Harness.Equal("/home/u/notes.txt", item.RemotePath, "远端路径由目录+名拼接");
            Harness.Equal(1, staging.StageCalls, "上传前必须经过暂存");
            Harness.Equal(1, sessions.TransferOpens, "入队时按需打开传输通道");

            Harness.Equal(1, await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false), "泵执行一条");
            Harness.Equal(SftpTransferState.Completed, item.State, "任务完成");
            Harness.Equal(4096L, item.Bytes, "字节数等于文件大小");
            Harness.Equal(100d, item.Progress, "进度 100%");
            Harness.Equal(1, session.Transfers.Count, "只调用一次 Core 的 TransferAsync");
            Harness.Check(session.Transfers[0].Upload, "方向是上传");
            Harness.Sequence([staging.Staged[0].Path], staging.Released, "暂存源在结束后被成对释放");
            Harness.Check(!File.Exists(staging.Staged[0].Path), "暂存文件已从磁盘删除");
            staging.Cleanup();
        }
    }

    private static async Task UploadConflictAskThrowsBeforeStagingAsync()
    {
        var (queue, staging, _, session) = NewQueue();
        session.Existing.Add("/home/u/notes.txt");
        using (queue)
        {
            var error = await Harness.ThrowsAsync<SftpConflictDetectedException>(
                () => queue.EnqueueUploadAsync(Source("notes.txt", 10), "/home/u", null,
                    SftpConflictPolicy.Ask, CancellationToken.None), "Ask 策略遇到同名必须抛冲突").ConfigureAwait(false);
            Harness.Equal("/home/u/notes.txt", error.RemotePath, "冲突异常携带远端路径");
            Harness.Equal(0, staging.StageCalls, "冲突确认前**不**复制大文件到暂存");
            staging.Cleanup();
        }
    }

    private static async Task UploadConflictSkipDoesNotStageAsync()
    {
        var (queue, staging, _, session) = NewQueue();
        session.Existing.Add("/home/u/notes.txt");
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(
                Source("notes.txt", 10), "/home/u", null, SftpConflictPolicy.Skip, CancellationToken.None)
                .ConfigureAwait(false);
            Harness.Equal(SftpTransferState.Canceled, item.State, "跳过策略不发起传输");
            Harness.Equal(SftpTransferCancelReason.PolicySkipped, item.CancelReason, "取消原因是策略跳过");
            Harness.Equal("已跳过", item.StateText, "状态文案");
            Harness.Equal(0, staging.StageCalls, "跳过时零暂存");
            Harness.Equal(0, await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false), "没有可执行任务");
            staging.Cleanup();
        }
    }

    private static async Task UploadConflictRenamePicksFreeNameAsync()
    {
        var (queue, staging, _, session) = NewQueue();
        session.Existing.Add("/home/u/notes.txt");
        session.Existing.Add("/home/u/notes (1).txt");
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(
                Source("notes.txt", 10), "/home/u", null, SftpConflictPolicy.Rename, CancellationToken.None)
                .ConfigureAwait(false);
            Harness.Equal("/home/u/notes (2).txt", item.RemotePath, "选到第一个未被占用的名字");
            Harness.Check(item.Plan is { Replace: false }, "改名后不再走覆盖路径（Replace=false）");
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);
            Harness.Equal(SftpTransferState.Completed, item.State, "改名后正常传输");
            staging.Cleanup();
        }
    }

    private static async Task InvalidRemoteNameRejectedBeforeStagingAsync()
    {
        var (queue, staging, _, _) = NewQueue();
        using (queue)
        {
            await Harness.ThrowsAsync<IOException>(
                () => queue.EnqueueUploadAsync(Source("a/b.txt", 10), "/home/u", null,
                    SftpConflictPolicy.Overwrite, CancellationToken.None), "含 / 的名字必须被拒").ConfigureAwait(false);
            await Harness.ThrowsAsync<IOException>(
                () => queue.EnqueueUploadAsync(Source("x", 10), "/home/u", "..",
                    SftpConflictPolicy.Overwrite, CancellationToken.None), ".. 名字必须被拒").ConfigureAwait(false);
            Harness.Equal(0, staging.StageCalls, "非法名字在暂存之前就被拒");
            staging.Cleanup();
        }
    }

    private static async Task DownloadReservesCommitsAndReleasesAsync()
    {
        var session = new FakeFileSession();
        session.Entries = [FakeFileSession.File("/home/u/data.bin", 100)];
        var (queue, staging, sessions, _) = NewQueue(session);
        using (queue)
        {
            var destination = new FakeDestination("data.bin");
            SftpTransferItem item = await queue.EnqueueDownloadAsync(
                session.Entries[0], destination, CancellationToken.None).ConfigureAwait(false);

            Harness.Equal(1, staging.Reserved.Count, "下载前必须预留一个私有暂存路径");
            Harness.Check(staging.Reserved[0].EndsWith(".bin", StringComparison.Ordinal), "暂存扩展名来自远端名");
            Harness.Equal("data.bin", item.DisplayName, "展示名是远端文件名");

            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);
            Harness.Equal(SftpTransferState.Completed, item.State, "下载完成");
            Harness.Equal(100L, destination.Written.Length, "提交到目标的字节数");
            Harness.Equal("abcde", System.Text.Encoding.ASCII.GetString(destination.Written.ToArray(), 0, 5),
                "提交内容来自 Core 传下来的文件");
            Harness.Sequence([staging.Reserved[0]], staging.Released, "中转文件在提交后被释放");
            Harness.Check(!File.Exists(staging.Reserved[0]), "暂存里不再有明文文件");
            staging.Cleanup();
        }
    }

    /// <summary>
    /// iOS 流程：先下载到私有暂存，再由页面导出。导出成功前暂存**不得**被删；
    /// 导出成功后 <see cref="SftpTransferItem.Exported"/> 为真且暂存被释放。
    /// </summary>
    private static async Task DeferredExportKeepsStagingAsync()
    {
        var session = new FakeFileSession();
        session.Entries =
        [
            FakeFileSession.File("/home/u/a.bin", 10),
            FakeFileSession.File("/home/u/b.bin", 20),
        ];
        var (queue, staging, _, _) = NewQueue(session);
        using (queue)
        {
            var ready = new List<SftpTransferItem>();
            queue.ReadyToExport += item => ready.Add(item);

            SftpTransferItem first = await queue.EnqueueDownloadAsync(
                session.Entries[0], destination: null, CancellationToken.None).ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);

            Harness.Equal(SftpTransferState.Completed, first.State, "下载完成");
            Harness.Check(first.AwaitingExport, "等待导出");
            Harness.Sequence([first], ready, "ReadyToExport 广播一次");
            Harness.Equal(0, staging.Released.Count, "导出前暂存必须保留（iOS 导出需要文件存在）");
            Harness.Check(File.Exists(staging.Reserved[0]), "暂存文件仍在磁盘上");

            queue.CompleteExport(first);
            Harness.Check(first.Exported, "导出成功");
            Harness.Check(!first.AwaitingExport, "不再等待导出");
            Harness.Sequence([staging.Reserved[0]], staging.Released, "导出成功后释放暂存");
            Harness.Check(!File.Exists(staging.Reserved[0]), "暂存文件已删除");

            SftpTransferItem second = await queue.EnqueueDownloadAsync(
                session.Entries[1], destination: null, CancellationToken.None).ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);
            queue.AbortExport(second);
            Harness.Check(!second.Exported, "导出被放弃");
            Harness.Equal(2, staging.Released.Count, "放弃导出也必须释放暂存（绝不留明文）");
            staging.Cleanup();
        }
    }

    /// <summary>
    /// <see cref="SftpTransferQueue.ExportStagedAsync"/>：导出成功 → 释放；导出取消/抛错 → 也释放；
    /// 非"等待导出"的任务直接返回 false 且**不动**暂存。
    /// </summary>
    private static async Task ExportThroughTargetReleasesStagingAsync()
    {
        var session = new FakeFileSession();
        session.Entries = [FakeFileSession.File("/home/u/a.bin", 10)];
        var (queue, staging, _, _) = NewQueue(session);
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueDownloadAsync(
                session.Entries[0], destination: null, CancellationToken.None).ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);

            // 未等待导出的任务不能导出（防止把上传源当导出文件交出去）。
            SftpTransferItem upload = await queue.EnqueueUploadAsync(
                Source("b.txt", 4), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);
            var probe = new FakeExportTarget();
            Harness.Check(!await queue.ExportStagedAsync(upload, probe, CancellationToken.None).ConfigureAwait(false),
                "非 AwaitingExport 的任务拒绝导出");
            Harness.Equal(0, probe.Names.Count, "拒绝时不调用平台导出器");

            var ok = new FakeExportTarget { Result = true };
            Harness.Check(await queue.ExportStagedAsync(item, ok, CancellationToken.None).ConfigureAwait(false),
                "导出成功返回 true");
            Harness.Sequence(["a.bin"], ok.Names, "导出器收到建议名");
            Harness.Check(item.Exported && !item.AwaitingExport, "标记为已导出");
            Harness.Sequence([staging.Reserved[0]], staging.Released, "导出成功后释放暂存");

            SftpTransferItem second = await queue.EnqueueDownloadAsync(
                session.Entries[0], destination: null, CancellationToken.None).ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);
            var cancel = new FakeExportTarget { Result = false };
            Harness.Check(!await queue.ExportStagedAsync(second, cancel, CancellationToken.None).ConfigureAwait(false),
                "用户取消导出返回 false");
            Harness.Check(!second.Exported && !second.AwaitingExport, "取消后不再等待导出");
            Harness.Equal(2, staging.Released.Count, "取消导出也释放暂存（绝不留明文）");

            SftpTransferItem third = await queue.EnqueueDownloadAsync(
                session.Entries[0], destination: null, CancellationToken.None).ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);
            var broken = new FakeExportTarget { Error = new IOException("选择器不可用") };
            Harness.Check(!await queue.ExportStagedAsync(third, broken, CancellationToken.None).ConfigureAwait(false),
                "导出器抛错按失败处理");
            Harness.Equal(3, staging.Released.Count, "抛错也释放暂存");

            staging.Cleanup();
        }
    }

    private static async Task DownloadOversizeAndSpaceChecksAsync()
    {
        var session = new FakeFileSession();
        var staging = new FakeStaging { MaxSingleFileBytes = 1024 };
        var queue = new SftpTransferQueue(new FakeSessions("tab-1", session), staging);
        using (queue)
        {
            await Harness.ThrowsAsync<StagingLimitException>(
                () => queue.EnqueueDownloadAsync(FakeFileSession.File("/home/u/big.bin", 4096),
                    new FakeDestination("big.bin"), CancellationToken.None), "超过单文件上限必须拒绝").ConfigureAwait(false);
            Harness.Equal(0, staging.Reserved.Count, "超过上限时连暂存都不预留");

            await Harness.ThrowsAsync<IOException>(
                () => queue.EnqueueDownloadAsync(FakeFileSession.Folder("/home/u/dir"),
                    new FakeDestination("dir"), CancellationToken.None), "目录下载首版必须拒绝").ConfigureAwait(false);

            await Harness.ThrowsAsync<IOException>(
                () => queue.EnqueueDownloadAsync(FakeFileSession.Link("/home/u/link"),
                    new FakeDestination("link"), CancellationToken.None), "符号链接必须拒绝").ConfigureAwait(false);
        }
        staging.Cleanup();

        // 空间不足：探测值 < 文件大小 + 64 MiB 余量。
        var crowded = new FakeStaging { MaxSingleFileBytes = long.MaxValue };
        var tight = new SftpTransferQueue(new FakeSessions("tab-1", new FakeFileSession()), crowded,
            new FakeSpace(1024L));
        using (tight)
        {
            await Harness.ThrowsAsync<StagingSpaceException>(
                () => tight.EnqueueDownloadAsync(FakeFileSession.File("/home/u/data.bin", 100),
                    new FakeDestination("data.bin"), CancellationToken.None), "空间预检失败必须拒绝").ConfigureAwait(false);
        }
        crowded.Cleanup();
    }

    private static async Task CancelRunningDiscardsAndReleasesAsync()
    {
        var session = new FakeFileSession();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransferHandler = async (plan, progress, token) =>
        {
            await gate.Task.WaitAsync(token).ConfigureAwait(false);
        };

        var (queue, staging, _, _) = NewQueue(session);
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(
                Source("big.bin", 2048), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);

            Task<int> pump = queue.PumpAsync(CancellationToken.None);
            await Harness.WaitUntilAsync(() => item.State == SftpTransferState.Running, "任务进入传输中");
            queue.Cancel(item);

            await pump.ConfigureAwait(false);
            Harness.Equal(SftpTransferState.Canceled, item.State, "取消后状态是 Canceled");
            Harness.Equal(SftpTransferCancelReason.User, item.CancelReason, "原因是用户取消");
            Harness.Equal(1, session.Discards.Count, "取消时必须清掉远端/本地 partial");
            Harness.Sequence([staging.Staged[0].Path], staging.Released, "取消也成对释放暂存");
            staging.Cleanup();
        }
    }

    private static async Task FailureCleansStagingAndMarksFailedAsync()
    {
        var session = new FakeFileSession();
        session.TransferHandler = (plan, progress, token) => throw new IOException("磁盘已满");
        var (queue, staging, _, _) = NewQueue(session);
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(
                Source("x.txt", 32), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);
            Harness.Equal(SftpTransferState.Failed, item.State, "异常必须落到 Failed");
            Harness.Equal("磁盘已满", item.Failure, "保留原始错误文本");
            Harness.Equal(1, session.Discards.Count, "失败时清理 partial");
            Harness.Sequence([staging.Staged[0].Path], staging.Released, "失败时释放暂存");
            staging.Cleanup();
        }
    }

    private static async Task BackgroundAbortCancelsEverythingAsync()
    {
        var session = new FakeFileSession();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransferHandler = async (plan, progress, token) =>
            await gate.Task.WaitAsync(token).ConfigureAwait(false);
        var (queue, staging, _, _) = NewQueue(session);
        using (queue)
        {
            var interrupted = new List<SftpTransferItem>();
            queue.InterruptedByBackground += item => interrupted.Add(item);

            SftpTransferItem running = await queue.EnqueueUploadAsync(
                Source("one.bin", 64), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);
            SftpTransferItem queued = await queue.EnqueueUploadAsync(
                Source("two.bin", 64), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);

            Task<int> pump = queue.PumpAsync(CancellationToken.None);
            await Harness.WaitUntilAsync(() => running.State == SftpTransferState.Running, "第一条在传输");
            Harness.Equal(2, queue.AbortForBackground(), "运行中 + 排队中各算一项");
            await pump.ConfigureAwait(false);

            Harness.Equal(SftpTransferState.Canceled, queued.State, "排队项立刻取消");
            Harness.Equal(SftpTransferCancelReason.Background, queued.CancelReason, "排队项原因=Background");
            Harness.Equal(SftpTransferState.Canceled, running.State, "运行项也被中止");
            Harness.Equal(SftpTransferCancelReason.Background, running.CancelReason, "运行项原因=Background");
            Harness.Sequence([queued], interrupted, "中断事件只对立刻取消的排队项触发，供 UI 弹提示");
            Harness.Equal(0, queue.PendingCount, "队列清空");
            Harness.Equal(2, staging.Released.Count, "两条任务的暂存都被释放");
            staging.Cleanup();
        }
    }

    private static async Task ProgressIsThrottledAsync()
    {
        var session = new FakeFileSession();
        session.TransferHandler = async (plan, progress, token) =>
        {
            // 模拟 Core 的细粒度回调：1000 次 1 字节。
            for (int index = 1; index <= plan.Size; index++)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(index);
                await Task.Yield();
            }
        };
        var (queue, staging, _, _) = NewQueue(session);
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(
                Source("tick.bin", 1000), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);

            Harness.Check(item.ProgressReports is > 2 and <= 101,
                $"按百分比节流（实际 {item.ProgressReports} 次，不应等于 1000 次）");
            Harness.Equal(1000L, item.Bytes, "最终字节数正确（节流不丢最终值）");
            Harness.Equal(100d, item.Progress, "完成时进度 100%");
            staging.Cleanup();
        }
    }

    private static async Task OneTransferAtATimeAsync()
    {
        var session = new FakeFileSession();
        session.TransferHandler = async (plan, progress, token) =>
        {
            await Task.Delay(15, token).ConfigureAwait(false);
            progress?.Report(plan.Size);
        };
        var (queue, staging, _, _) = NewQueue(session);
        using (queue)
        {
            for (int index = 0; index < 3; index++)
                await queue.EnqueueUploadAsync(Source($"f{index}.bin", 32), "/home/u", null,
                    SftpConflictPolicy.Overwrite, CancellationToken.None).ConfigureAwait(false);

            Harness.Equal(3, await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false), "三条任务依次执行");
            Harness.Equal(1, session.MaxTransferConcurrency, "同一时刻只有一条传输（Core 的 gate 也是这个语义）");
            Harness.Equal(3, queue.Items.Count(x => x.State == SftpTransferState.Completed), "全部完成");
            staging.Cleanup();
        }
    }

    /// <summary>
    /// 队列在把暂存路径交给 Core **之前**必须过一遍 <see cref="ILocalPathPolicy.ValidateStagingPath"/>
    /// （T3 §4.3 的第四条防线）。这里用一个"永远拒绝"的策略证明这道门确实存在。
    /// </summary>
    private static async Task StagingPathOutsideRootRejectedAsync()
    {
        var session = new FakeFileSession();
        var staging = new FakeStaging();
        var queue = new SftpTransferQueue(new FakeSessions("tab-1", session), staging,
            space: null, policy: new RejectingPolicy());
        using (queue)
        {
            SftpTransferItem item = await queue.EnqueueUploadAsync(
                Source("x.txt", 8), "/home/u", null, SftpConflictPolicy.Overwrite, CancellationToken.None)
                .ConfigureAwait(false);
            await queue.PumpAsync(CancellationToken.None).ConfigureAwait(false);
            Harness.Equal(SftpTransferState.Failed, item.State, "路径策略拒绝时必须失败");
            Harness.Equal(0, session.Transfers.Count, "绝不把未通过策略的路径交给 Core");
            Harness.Equal(1, staging.Released.Count, "失败也成对释放暂存");
            staging.Cleanup();
        }
    }

    /// <summary>总是指出"暂存路径不在受控目录内"的策略替身。</summary>
    private sealed class RejectingPolicy : ILocalPathPolicy
    {
        public bool IsCaseSensitive => false;

        public string SanitizeFileName(string remoteName) => remoteName;

        public string CombineInside(string directory, string childName) => Path.Combine(directory, childName);

        public bool IsInside(string directory, string candidate) => true;

        public void ValidateStagingPath(string path, string stagingRoot) =>
            throw new StagingException("暂存路径不在受控目录内，已拒绝。");
    }
}
