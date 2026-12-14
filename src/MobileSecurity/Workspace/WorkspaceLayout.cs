// src/MobileSecurity/Workspace/WorkspaceLayout.cs（新增）
using System.Globalization;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 移动端工作区根布局。**只复刻桌面真正互通的部分**：
/// <list type="bullet">
/// <item><c>Data/</c> + <c>workspace.key</c>/<c>connections.apx</c>/<c>ssh-credentials.apx</c>：与桌面
///       <c>WorkspaceSelection.Available</c>（WorkspaceSelection.cs:23-26）逐字一致。</item>
/// <item><c>connections.apx</c> 的 AAD、camelCase、枚举字符串：由 Core 决定，见 §1.7.5。</item>
/// </list>
/// <b>刻意不做</b>：不写 <c>.apexshell-workspace</c> 标记（那是桌面便携目录的「下次启动用哪个工作区」状态，
/// 移动端写它会改变桌面行为）；不创建 <c>Data-&lt;guid&gt;</c> 多工作区（移动端单工作区）。
/// </summary>
public sealed class WorkspaceLayout
{
    public const string DataName = "Data";
    public const string JournalName = ".apex-restore-journal.json";
    public const string IncomingPrefix = ".incoming-";
    public const string ParkedPrefix = ".old-";
    public const string FailedPrefix = ".failed-";

    public WorkspaceLayout(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }
    public string Data => Path.Combine(Root, DataName);
    public string JournalPath => Path.Combine(Root, JournalName);

    public string NewIncoming() => Path.Combine(Root, IncomingPrefix + Guid.NewGuid().ToString("N"));

    /// <summary><c>.old-20251214T081500Z-&lt;guid&gt;</c>：名字里带时间戳，便于按序清理。</summary>
    public string NewParked(DateTimeOffset now) =>
        Path.Combine(Root, $"{ParkedPrefix}{now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}");

    public string NewFailed(DateTimeOffset now) =>
        Path.Combine(Root, $"{FailedPrefix}{now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}");

    public static bool IsIncoming(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).StartsWith(IncomingPrefix, StringComparison.Ordinal);

    public static bool IsParked(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).StartsWith(ParkedPrefix, StringComparison.Ordinal);

    /// <summary>枚举候选目录（不含 Data 本身）。排序：名字倒序 ≈ 时间倒序（时间戳在前缀里）。</summary>
    public IReadOnlyList<string> EnumerateChildren()
    {
        if (!Directory.Exists(Root)) return [];
        return Directory.EnumerateDirectories(Root)
            .Where(path => IsIncoming(path) || IsParked(path) || Path.GetFileName(path).StartsWith(FailedPrefix, StringComparison.Ordinal))
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>可达性体检（不创建任何东西）。</summary>
    public WorkspaceLayoutState Inspect()
    {
        bool data = Directory.Exists(Data);
        bool key = File.Exists(Path.Combine(Data, "workspace.key"));
        bool connections = File.Exists(Path.Combine(Data, "connections.apx"));
        bool credentials = File.Exists(Path.Combine(Data, "ssh-credentials.apx"));
        return new WorkspaceLayoutState(data, key, connections, credentials, File.Exists(JournalPath));
    }
}

public sealed record WorkspaceLayoutState(bool DataExists, bool HasKey, bool HasConnections, bool HasCredentials, bool HasJournal)
{
    public bool IsCompleteWorkspace => DataExists && HasKey && HasConnections && HasCredentials;
}
