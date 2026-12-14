// src/Mobile/Features/Connections/ConnectionsViewModel.cs（新增，MAUI 层 · T4 ViewModel 骨架）
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ApexShell.Mobile.Security;
using Microsoft.Maui.Controls;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Connections;

/// <summary>列表行：连接 + 所属分组名 + 可用性（桌面专属标记直接来自能力判定）。</summary>
public sealed record ConnectionRow(ServerProfile Server, string GroupName, MobileAvailability Availability)
{
    public bool IsDesktopOnly => !Availability.CanConnect;
    public string Badge => Availability.ReasonKey is { } reason ? MobileStrings.T(reason) : string.Empty;
}

/// <summary>回收站行：剩余天数由 <see cref="ConnectionTrash"/> 算，不在 UI 里写 30。</summary>
public sealed record TrashRow(Guid Id, string Name, bool IsGroup, int DaysRemaining, bool KeepsCredential);

/// <summary>
/// 连接列表/分组/搜索/面包屑/回收站。全部业务在 <see cref="ConnectionTree"/>、
/// <see cref="ConnectionRepository"/>、<see cref="ConnectionEditorService"/> 里，本类只做绑定与命令。
/// </summary>
public sealed class ConnectionsViewModel : INotifyPropertyChanged
{
    private readonly ConnectionRepository repository;
    private readonly ConnectionEditorService editor;
    private string filter = string.Empty;
    private Guid? currentGroup;
    private bool showDeleted;
    private ProtocolKind? protocolFilter;
    private ConnectionTree tree;
    private string? status;

    public ConnectionsViewModel(ConnectionRepository repository, ConnectionEditorService editor)
    {
        this.repository = repository ?? throw new ArgumentNullException(nameof(repository));
        this.editor = editor ?? throw new ArgumentNullException(nameof(editor));
        tree = ConnectionTree.Build(repository.Workspace);
        RefreshCommand = new Command(Reload);
        GoUpCommand = new Command(GoUp);
        OpenGroupCommand = new Command<ConnectionNode>(OpenGroup);
        DeleteSelectedCommand = new Command<ConnectionNode>(DeleteSelected);
        RestoreCommand = new Command<TrashRow>(Restore);
        Reload();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ConnectionNode> Roots { get; } = [];
    public ObservableCollection<ConnectionRow> Rows { get; } = [];
    public ObservableCollection<TrashRow> Trash { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand GoUpCommand { get; }
    public ICommand OpenGroupCommand { get; }
    public ICommand DeleteSelectedCommand { get; }
    public ICommand RestoreCommand { get; }

    public string Filter { get => filter; set { if (Set(ref filter, value)) Reload(); } }
    public bool ShowDeleted { get => showDeleted; set { if (Set(ref showDeleted, value)) Reload(); } }
    public Guid? CurrentGroup { get => currentGroup; private set => Set(ref currentGroup, value); }
    public string Breadcrumb => tree.Breadcrumb(CurrentGroup, MobileStrings.T("未分组"));
    public bool IsRoot => CurrentGroup is null;
    public string? Status { get => status; private set => Set(ref status, value); }

    /// <summary>进入子分组（列表页下钻）或回到上级。面包屑同样调用它。</summary>
    private void OpenGroup(ConnectionNode? node)
    {
        if (node?.Group is not { } group) return;
        CurrentGroup = group.Id;
        Reload();
    }

    private void GoUp()
    {
        if (CurrentGroup is not Guid id) return;
        // PathTo 返回「根 → 当前」（含自身）。上级 = 倒数第二个；已是一级分组 → 回到根。
        var path = tree.PathTo(id);
        CurrentGroup = path.Count >= 2 ? path[^2].Id : null;
        Reload();
    }

    /// <summary>删除到回收站。失败数来自 <see cref="DeletionReport"/>，与桌面提示口径一致。</summary>
    private void DeleteSelected(ConnectionNode? node)
    {
        if (node is null) return;
        var servers = node.Server is { } server ? new HashSet<Guid> { server.Id } : [];
        var groups = node.Group is { } group ? new HashSet<Guid> { group.Id } : [];
        if (servers.Count == 0 && groups.Count == 0) return;

        var report = editor.Delete(servers, groups);
        Status = report.CredentialFailures == 0
            ? $"已删除 {report.Outcome.Servers} 条连接、{report.Outcome.Groups} 个分组，可在「显示已删除」中恢复。"
            : $"已删除，但有 {report.CredentialFailures} 条连接的凭据未能清除。";
        Reload();
    }

    private void Restore(TrashRow? row)
    {
        if (row is null) return;
        var outcome = editor.Restore(
            row.IsGroup ? [] : new HashSet<Guid> { row.Id },
            row.IsGroup ? new HashSet<Guid> { row.Id } : []);
        Status = outcome.Restored == outcome.Requested
            ? $"已恢复 {outcome.Restored} 项。"
            : $"已恢复 {outcome.Restored}/{outcome.Requested} 项：已有同名或重复记录。";
        Reload();
    }

    /// <summary>重新加载（含 30 天清扫。长驻 App 靠这里与前台回调触发，WorkspaceStore.Load 只管冷启动）。</summary>
    public void Reload()
    {
        try { repository.SweepExpired(DateTimeOffset.UtcNow); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Status = $"回收站清理失败：{error.Message}"; }

        tree = ConnectionTree.Build(repository.Workspace, Filter, protocolFilter, ShowDeleted);
        Roots.Clear();
        foreach (var node in tree.Roots) Roots.Add(node);

        Rows.Clear();
        foreach (var node in tree.Children(CurrentGroup))
        {
            if (node.Server is { } server)
                Rows.Add(new ConnectionRow(server, Breadcrumb, ConnectionCapabilities.Check(server, repository.Workspace)));
        }

        Trash.Clear();
        if (ShowDeleted)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var entry in ConnectionTrash.Entries(repository.Workspace, now))
                Trash.Add(new TrashRow(entry.Id, entry.Name, entry.IsGroup,
                    ConnectionTrash.DaysRemaining(repository.Workspace, entry.Id, now), false));
        }

        Raise(nameof(Breadcrumb));
        Raise(nameof(IsRoot));
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(property);
        return true;
    }

    private void Raise(string? property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
