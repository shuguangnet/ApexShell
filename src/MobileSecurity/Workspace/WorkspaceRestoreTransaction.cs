// src/MobileSecurity/Workspace/WorkspaceRestoreTransaction.cs（新增）
namespace ApexShell.Mobile.Security;

public enum RestoreStage
{
    Previewed,
    Unpacked,
    Verified,
    Installed,
    RolledBack,
    Failed,
    /// <summary>需要人工处理（旧 Data 已移走但新 Data 未就位，且回滚也失败）。</summary>
    Unrecoverable,
}

public sealed record TransactionResult(RestoreStage Stage, string? ParkedPath, string? Message);

/// <summary>
/// 「旧 Data 让位、新 Data 就位」的两步改名事务。**不涉及解密**，纯粹是文件系统操作，
/// 因此可以在测试里注入任意一步失败。
/// <para>
/// 关键顺序（每一步都可崩溃）：
/// <code>
/// 1. 写标记(phase=Parked, incoming, parked)
/// 2. Move(Data → parked)              ← 崩溃点 A：Data 缺失、parked 在、incoming 在 → 冷启动回滚
/// 3. 写标记(phase=Installing)
/// 4. Move(incoming → Data)            ← 崩溃点 B：Data 在（新）、parked 在 → 冷启动保留新 Data
/// 5. 删除标记
/// </code>
/// 两个崩溃点的语义都已在 <see cref="RestoreJournal.Recover"/> 里覆盖。
/// </para>
/// </summary>
public sealed class WorkspaceRestoreTransaction
{
    private readonly WorkspaceLayout layout;
    private readonly IWorkspaceFileSystem fs;
    private readonly Func<DateTimeOffset> clock;

    public WorkspaceRestoreTransaction(WorkspaceLayout layout, IWorkspaceFileSystem fs, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(fs);
        this.layout = layout;
        this.fs = fs;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>把已解包且已校验的 <paramref name="incoming"/> 安装成 <c>Data</c>。</summary>
    public TransactionResult Install(string incoming, string? backupFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(incoming);
        if (!fs.DirectoryExists(incoming)) return new(RestoreStage.Failed, null, "解包目录不存在，导入已取消。");

        var now = clock();
        string? parked = null;
        if (fs.DirectoryExists(layout.Data))
        {
            parked = layout.NewParked(now);
            RestoreJournal.Write(fs, layout.JournalPath,
                new RestoreJournalEntry(RestoreJournal.Version, RestorePhase.Parked, incoming, parked, now, backupFileName));
            try { fs.MoveDirectory(layout.Data, parked); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                RestoreJournal.Clear(fs, layout.JournalPath);
                TryDelete(incoming);
                return new(RestoreStage.Failed, null, $"无法移走当前工作区（{error.Message}）。当前数据未受影响。");
            }
        }
        else
        {
            RestoreJournal.Write(fs, layout.JournalPath,
                new RestoreJournalEntry(RestoreJournal.Version, RestorePhase.Parked, incoming, null, now, backupFileName));
        }

        RestoreJournal.Write(fs, layout.JournalPath,
            new RestoreJournalEntry(RestoreJournal.Version, RestorePhase.Installing, incoming, parked, now, backupFileName));

        try
        {
            fs.MoveDirectory(incoming, layout.Data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 回滚：parked → Data。回滚成功才清标记；否则留给冷启动。
            if (parked is not null && fs.DirectoryExists(parked))
            {
                try
                {
                    fs.MoveDirectory(parked, layout.Data);
                    RestoreJournal.Clear(fs, layout.JournalPath);
                    TryDelete(incoming);
                    return new(RestoreStage.RolledBack, parked, $"导入失败（{error.Message}），已还原原来的工作区。");
                }
                catch (Exception rollback)
                {
                    return new(RestoreStage.Unrecoverable, parked,
                        $"导入失败且无法自动还原（{rollback.Message}）。原工作区保留在 {parked}，重启应用会自动重试还原。");
                }
            }

            RestoreJournal.Clear(fs, layout.JournalPath);
            TryDelete(incoming);
            return new(RestoreStage.Failed, null, $"导入失败（{error.Message}）。当前数据未受影响。");
        }

        RestoreJournal.Clear(fs, layout.JournalPath);
        return new(RestoreStage.Installed, parked, null);
    }

    /// <summary>「回退到导入前的工作区」：把当前 Data 推到 <c>.failed-*</c>，再把 parked 改回来。</summary>
    public TransactionResult Rollback(string parked)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parked);
        if (!fs.DirectoryExists(parked)) return new(RestoreStage.Failed, null, "找不到可回退的旧工作区。");

        string? failed = null;
        try
        {
            if (fs.DirectoryExists(layout.Data))
            {
                failed = layout.NewFailed(clock());
                fs.MoveDirectory(layout.Data, failed);
            }
            fs.MoveDirectory(parked, layout.Data);
            return new(RestoreStage.Installed, failed, "已回退到导入前的工作区。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 尽力把 Data 还原回去，避免两头都没有。
            if (failed is not null && !fs.DirectoryExists(layout.Data) && fs.DirectoryExists(failed))
            {
                try { fs.MoveDirectory(failed, layout.Data); }
                catch (Exception) { /* 只能交给用户 */ }
            }
            return new(RestoreStage.Unrecoverable, failed, $"回退失败（{error.Message}）。请勿清理应用数据。");
        }
    }

    private void TryDelete(string path)
    {
        try { if (fs.DirectoryExists(path)) fs.DeleteDirectory(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
