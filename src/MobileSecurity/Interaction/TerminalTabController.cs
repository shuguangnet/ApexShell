// src/MobileSecurity/Interaction/TerminalTabController.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>标签的连接状态。值域与 <see cref="TerminalSessionState"/> 一一对应（T6 不引入第二套语义）。</summary>
public enum TerminalTabState
{
    Idle = 0,
    Connecting,
    Connected,
    Recovering,
    Disconnected,
    Failed,
}

/// <summary>一个标签。不可变的部分（Id / ServerId）只由 <see cref="TerminalTabController"/> 创建时给。</summary>
public sealed class TerminalTab
{
    internal TerminalTab(string id, Guid serverId, string defaultTitle)
    {
        Id = id;
        ServerId = serverId;
        DefaultTitle = defaultTitle;
        Title = defaultTitle;
    }

    public string Id { get; }
    public Guid ServerId { get; }

    /// <summary>打开时的默认标题（来自 <c>ServerProfile.Name</c>），重命名清空时回退到它。</summary>
    public string DefaultTitle { get; }

    /// <summary>用户自定义标题；null/空 = 用 <see cref="DefaultTitle"/>。</summary>
    public string? CustomTitle { get; private set; }

    public string Title { get; private set; }

    public TerminalTabState State { get; internal set; }

    internal void Rename(string? title)
    {
        CustomTitle = string.IsNullOrWhiteSpace(title) ? null : title;
        Title = CustomTitle ?? DefaultTitle;
    }
}

public enum TerminalTabChangeKind { Opened, Activated, Renamed, StateChanged, Closed }

public sealed record TerminalTabChange(TerminalTabChangeKind Kind, string TabId, string? Detail = null);

/// <summary>关闭前的计划（UI 据此决定要不要二次确认）。</summary>
public sealed record TerminalClosePlan(
    string TabId,
    TerminalTabState State,
    bool ShouldConfirm,
    bool IsLast,
    string? NextActiveId);

/// <summary>
/// 多标签的纯状态机。**不创建视图、不连 SSH、不碰 UI**：
/// 只维护用户可见顺序、活跃指针、标题与状态，并给出"下一个活跃标签"。
/// <para>
/// 关闭后的活跃指针规则**逐字**对齐桌面 `MainWindow.xaml.cs:1005-1013` 的
/// <c>sessions[Math.Min(index, sessions.Count - 1)]</c>：右邻优先，末位取左邻。
/// </para>
/// </summary>
public sealed class TerminalTabController
{
    /// <summary>标签上限（T1 §2.4.3 的"建议首版 6"）。</summary>
    public const int MaxTabs = 6;

    /// <summary>标题最大长度（防止 1MB 的标签名进入布局）。</summary>
    public const int MaxTitleLength = 64;

    private readonly List<TerminalTab> tabs = new();
    private readonly Func<string> idFactory;
    private string? activeId;

    public TerminalTabController(Func<string>? idFactory = null)
    {
        this.idFactory = idFactory ?? static () => Guid.NewGuid().ToString("N");
    }

    /// <summary>任何变更都会触发（MAUI 层负责切主线程刷新标签栏）。</summary>
    public event Action<TerminalTabChange>? Changed;

    public IReadOnlyList<TerminalTab> Tabs => tabs;
    public int Count => tabs.Count;
    public string? ActiveId => activeId;
    public TerminalTab? Active => activeId is null ? null : Find(activeId);

    public string[] OrderedIds => tabs.Select(tab => tab.Id).ToArray();

    public TerminalTab? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        foreach (TerminalTab tab in tabs)
            if (string.Equals(tab.Id, id, StringComparison.Ordinal)) return tab;
        return null;
    }

    public int IndexOf(string? id)
    {
        if (string.IsNullOrEmpty(id)) return -1;
        for (int index = 0; index < tabs.Count; index++)
            if (string.Equals(tabs[index].Id, id, StringComparison.Ordinal)) return index;
        return -1;
    }

    /// <summary>打开一个标签并激活它。</summary>
    public TerminalTab Open(Guid serverId, string defaultTitle)
    {
        if (tabs.Count >= MaxTabs)
            throw new InvalidOperationException($"最多同时打开 {MaxTabs} 个标签。");
        string id = NewId();
        var tab = new TerminalTab(id, serverId, NormalizeTitle(defaultTitle, "终端"));
        tabs.Add(tab);
        activeId = tab.Id;
        Raise(new TerminalTabChange(TerminalTabChangeKind.Opened, tab.Id));
        Raise(new TerminalTabChange(TerminalTabChangeKind.Activated, tab.Id));
        return tab;
    }

    /// <summary>切换活跃标签。返回 false 表示 id 不存在（调用方应忽略）。</summary>
    public bool Activate(string id)
    {
        if (Find(id) is null) return false;
        if (string.Equals(activeId, id, StringComparison.Ordinal)) return true;
        activeId = id;
        Raise(new TerminalTabChange(TerminalTabChangeKind.Activated, id));
        return true;
    }

    /// <summary>重命名。空白/控制字符会被清理；空结果回退默认标题。返回最终标题。</summary>
    public string? Rename(string id, string? title)
    {
        TerminalTab? tab = Find(id);
        if (tab is null) return null;
        tab.Rename(NormalizeTitle(title, tab.DefaultTitle));
        Raise(new TerminalTabChange(TerminalTabChangeKind.Renamed, tab.Id, tab.Title));
        return tab.Title;
    }

    /// <summary>更新状态（由 <c>TerminalSessionController.StateChanged</c> 驱动）。</summary>
    public bool SetState(string id, TerminalTabState state)
    {
        TerminalTab? tab = Find(id);
        if (tab is null || tab.State == state) return false;
        tab.State = state;
        Raise(new TerminalTabChange(TerminalTabChangeKind.StateChanged, id, state.ToString()));
        return true;
    }

    /// <summary>关闭计划：是否需要二次确认、关闭后谁接任活跃标签。</summary>
    public TerminalClosePlan? PlanClose(string id)
    {
        int index = IndexOf(id);
        if (index < 0) return null;
        TerminalTab tab = tabs[index];
        bool busy = TerminalTabVisuals.IsBusy(tab.State);
        return new TerminalClosePlan(
            TabId: tab.Id,
            State: tab.State,
            ShouldConfirm: busy,
            IsLast: tabs.Count == 1,
            NextActiveId: NextAfterClose(index));
    }

    /// <summary>真正移除。返回是否移除成功，并输出新的活跃标签。</summary>
    public bool Close(string id, out string? nextActiveId)
    {
        nextActiveId = activeId;
        int index = IndexOf(id);
        if (index < 0) return false;
        bool wasActive = string.Equals(activeId, id, StringComparison.Ordinal);
        tabs.RemoveAt(index);
        if (wasActive)
            activeId = tabs.Count == 0 ? null
                : index < tabs.Count ? tabs[index].Id        // 右邻
                : tabs[index - 1].Id;                        // 末位 → 左邻
        nextActiveId = activeId;
        Raise(new TerminalTabChange(TerminalTabChangeKind.Closed, id));
        if (activeId is not null) Raise(new TerminalTabChange(TerminalTabChangeKind.Activated, activeId));
        return true;
    }

    /// <summary>清空（页面销毁）。不触发 Closed 事件，由宿主逐个释放。</summary>
    public void Clear()
    {
        tabs.Clear();
        activeId = null;
    }

    private string? NextAfterClose(int index)
    {
        if (tabs.Count <= 1) return null;
        return index < tabs.Count - 1 ? tabs[index + 1].Id : tabs[index - 1].Id;
    }

    private string NewId()
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string candidate = idFactory();
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 128 || Find(candidate) is not null)
                continue;
            return candidate;
        }
        throw new InvalidOperationException("标签标识生成失败（重复或非法）。");
    }

    /// <summary>标题净化：去控制字符、折叠空白、截断 64 字符；空则用回退值。</summary>
    internal static string NormalizeTitle(string? title, string fallback)
    {
        if (string.IsNullOrWhiteSpace(title)) return fallback;
        var builder = new System.Text.StringBuilder(Math.Min(title.Length, MaxTitleLength));
        foreach (char character in title)
        {
            if (char.IsControl(character)) continue;
            builder.Append(character);
            if (builder.Length >= MaxTitleLength) break;
        }
        string value = builder.ToString().Trim();
        return value.Length == 0 ? fallback : value;
    }

    private void Raise(TerminalTabChange change) => Changed?.Invoke(change);
}

/// <summary>状态 → 视觉键（UI 上色/无障碍朗读用；不引入颜色类型，保持可测）。</summary>
public static class TerminalTabVisuals
{
    /// <summary>标签是否处于"有活动连接"（关闭前必须确认）。</summary>
    public static bool IsBusy(TerminalTabState state) =>
        state is TerminalTabState.Connecting or TerminalTabState.Connected or TerminalTabState.Recovering;

    /// <summary>可用于 <c>AutomationProperties.Name</c> 的稳定键。</summary>
    public static string StateKey(TerminalTabState state) => state switch
    {
        TerminalTabState.Idle => "idle",
        TerminalTabState.Connecting => "connecting",
        TerminalTabState.Connected => "connected",
        TerminalTabState.Recovering => "recovering",
        TerminalTabState.Disconnected => "disconnected",
        TerminalTabState.Failed => "failed",
        _ => "unknown",
    };

    /// <summary>状态点的颜色（十六进制，不依赖 MAUI 的 Color 类型）。</summary>
    public static string StateColor(TerminalTabState state) => state switch
    {
        TerminalTabState.Idle => "#677891",
        TerminalTabState.Connecting => "#975B10",
        TerminalTabState.Connected => "#087956",
        TerminalTabState.Recovering => "#925209",
        TerminalTabState.Disconnected => "#657994",
        TerminalTabState.Failed => "#BD2442",
        _ => "#677891",
    };

    /// <summary>状态文案（中文原文作 key，由 <c>MobileStrings.T</c> 翻译）。</summary>
    public static string StateLabel(TerminalTabState state) => state switch
    {
        TerminalTabState.Idle => "未连接",
        TerminalTabState.Connecting => "连接中",
        TerminalTabState.Connected => "已连接",
        TerminalTabState.Recovering => "恢复中",
        TerminalTabState.Disconnected => "已断开",
        TerminalTabState.Failed => "连接失败",
        _ => "未知",
    };
}
