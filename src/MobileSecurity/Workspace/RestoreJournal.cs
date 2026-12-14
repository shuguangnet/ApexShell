// src/MobileSecurity/Workspace/RestoreJournal.cs（新增）
using System.Text.Json;

namespace ApexShell.Mobile.Security;

public enum RestorePhase
{
    /// <summary>解包进行中（incoming 可能不完整）。</summary>
    Unpacking,
    /// <summary>旧 Data 已（或即将）改名成 parked。</summary>
    Parked,
    /// <summary>incoming 正在（或即将）改名成 Data。</summary>
    Installing,
}

public sealed record RestoreJournalEntry(
    string Version,
    RestorePhase Phase,
    string? Incoming,
    string? Parked,
    DateTimeOffset StartedUtc,
    string? BackupFileName);

public enum RecoveryOutcome
{
    Nothing,
    /// <summary>旧工作区已还原（Data 恢复成替换前的样子）。</summary>
    RolledBack,
    /// <summary>新工作区已就位（前滚完成）。</summary>
    Forwarded,
    /// <summary>标记存在但不需要动作（例如 Data 已在、残留 incoming 已删除）。</summary>
    CleanedUp,
    /// <summary>事实不足以自动决定，保留标记，要求用户处理。</summary>
    NeedsManual,
}

public sealed record RecoveryResult(RecoveryOutcome Outcome, string? Parked, string Message);

/// <summary>
/// 导入事务标记。**不含任何秘密**（与 T3 的 <c>PendingKeySwitch</c> 同风格）。
/// <para>
/// 设计原则：<b>冷启动只信磁盘事实，不信标记里的 phase</b>。因为「写 phase」与「移动目录」是两次独立写盘，
/// 崩溃可能发生在其间的任意位置。标记的唯一作用是告诉自愈逻辑「incoming/parked 分别是哪个目录」。
/// </para>
/// </summary>
public static class RestoreJournal
{
    public const string Version = "1";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static void Write(IWorkspaceFileSystem fs, string path, RestoreJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(entry);
        fs.WriteAllTextAtomic(path, JsonSerializer.Serialize(entry, Options));
    }

    public static RestoreJournalEntry? Read(IWorkspaceFileSystem fs, string path)
    {
        try
        {
            var text = fs.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<RestoreJournalEntry>(text, Options);
        }
        catch (Exception error) when (error is JsonException or IOException or NotSupportedException)
        {
            // 标记损坏 = 当作没有标记：绝不因为一个 JSON 文件而拒绝启动。
            return null;
        }
    }

    public static void Clear(IWorkspaceFileSystem fs, string path)
    {
        try { if (fs.FileExists(path)) fs.DeleteFile(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>冷启动自愈。返回结果供解锁页展示「已还原上次未完成的导入」。</summary>
    public static RecoveryResult Recover(IWorkspaceFileSystem fs, WorkspaceLayout layout)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(layout);

        var entry = Read(fs, layout.JournalPath);
        if (entry is null)
        {
            // 没有标记：不动任何目录。遗留的 .incoming-* / .old-* 由 TrimParked 在解锁成功后清理。
            return new(RecoveryOutcome.Nothing, null, string.Empty);
        }

        bool data = fs.DirectoryExists(layout.Data);
        string? incoming = entry.Incoming;
        string? parked = entry.Parked;
        bool incomingExists = incoming is not null && fs.DirectoryExists(incoming);
        bool parkedExists = parked is not null && fs.DirectoryExists(parked);

        if (data)
        {
            // 前滚已完成（或从未开始）：清掉残留的 incoming，保留 parked 供回退。
            if (incomingExists) TryDelete(fs, incoming!);
            Clear(fs, layout.JournalPath);
            return new(RecoveryOutcome.CleanedUp, parked, "上次导入已完成或未开始，已清理临时目录。");
        }

        if (parkedExists)
        {
            // 旧工作区还在 → 回滚（数据安全优先；incoming 删除）。
            try
            {
                fs.MoveDirectory(parked!, layout.Data);
                if (incomingExists) TryDelete(fs, incoming!);
                Clear(fs, layout.JournalPath);
                return new(RecoveryOutcome.RolledBack, parked,
                    "上次导入未完成，已还原原来的工作区。备份文件未被修改，可以重新导入。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new(RecoveryOutcome.NeedsManual, parked,
                    $"上次导入未完成，且自动还原失败（{error.Message}）。请保留应用数据并联系支持，或重新导入备份。");
            }
        }

        if (incomingExists)
        {
            // 首次安装（本来就没有 Data）：前滚。
            try
            {
                fs.MoveDirectory(incoming!, layout.Data);
                Clear(fs, layout.JournalPath);
                return new(RecoveryOutcome.Forwarded, null, "上次导入未完成，已继续完成导入。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new(RecoveryOutcome.NeedsManual, null, $"上次导入未完成，且无法继续（{error.Message}）。");
            }
        }

        Clear(fs, layout.JournalPath);
        return new(RecoveryOutcome.NeedsManual, parked, "上次导入未完成，且找不到可恢复的目录。请从备份重新导入。");
    }

    /// <summary>只保留最近 <paramref name="keep"/> 个 <c>.old-*</c>。</summary>
    public static IReadOnlyList<string> TrimParked(IWorkspaceFileSystem fs, WorkspaceLayout layout, int keep)
    {
        var parked = layout.EnumerateChildren().Where(WorkspaceLayout.IsParked).ToArray();
        var removed = new List<string>();
        for (int i = keep; i < parked.Length; i++)
        {
            try { fs.DeleteDirectory(parked[i], recursive: true); removed.Add(parked[i]); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>清理超过 <paramref name="olderThan"/> 的 <c>.failed-*</c>（保留是给诊断用，不必永久）。</summary>
    public static IReadOnlyList<string> TrimFailed(IWorkspaceFileSystem fs, WorkspaceLayout layout, TimeSpan olderThan)
    {
        var cutoff = DateTimeOffset.UtcNow - olderThan;
        var removed = new List<string>();
        foreach (var path in layout.EnumerateChildren().Where(p => Path.GetFileName(p).StartsWith(WorkspaceLayout.FailedPrefix, StringComparison.Ordinal)))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(path) > cutoff.UtcDateTime) continue;
                fs.DeleteDirectory(path, recursive: true);
                removed.Add(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    private static void TryDelete(IWorkspaceFileSystem fs, string path)
    {
        try { fs.DeleteDirectory(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
