// tests/MobileInteraction/Fakes.cs（新增）
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal sealed class FakePreferenceStore : ITerminalPreferenceStore
{
    internal double? Stored { get; set; }
    internal int Writes { get; private set; }

    public double ReadFontSize(double fallback) => Stored ?? fallback;

    public void WriteFontSize(double size)
    {
        Stored = size;
        Writes++;
    }
}

internal sealed class FakeClipboard : ITerminalClipboard
{
    internal string? Text { get; set; }
    internal List<string> Writes { get; } = new();
    internal Exception? ReadFailure { get; set; }

    public Task<string?> ReadTextAsync(CancellationToken token) =>
        ReadFailure is null ? Task.FromResult(Text) : Task.FromException<string?>(ReadFailure);

    public Task WriteTextAsync(string text, CancellationToken token)
    {
        Writes.Add(text);
        return Task.CompletedTask;
    }
}

internal sealed class FakeUiHost : ITerminalUiHost
{
    internal Queue<string?> Prompts { get; } = new();
    internal Queue<TerminalDraftResult> Drafts { get; } = new();
    internal Queue<TerminalMenuAction?> Menus { get; } = new();
    internal List<string> Statuses { get; } = new();
    internal List<IReadOnlyList<TerminalMenuItem>> MenuRequests { get; } = new();
    internal int CommandPanels { get; private set; }
    internal int HistoryPanels { get; private set; }
    internal int SettingsPanels { get; private set; }
    internal bool ConfirmResult { get; set; } = true;

    public Task<string?> AskTextAsync(string title, string? seed, CancellationToken token) =>
        Task.FromResult(Prompts.Count > 0 ? Prompts.Dequeue() : null);

    public Task<TerminalDraftResult> ShowDraftAsync(string? seed, CancellationToken token) =>
        Task.FromResult(Drafts.Count > 0 ? Drafts.Dequeue() : new TerminalDraftResult(false, "", false));

    public Task<TerminalMenuAction?> ShowMenuAsync(IReadOnlyList<TerminalMenuItem> items, CancellationToken token)
    {
        MenuRequests.Add(items);
        return Task.FromResult(Menus.Count > 0 ? Menus.Dequeue() : (TerminalMenuAction?)null);
    }

    public Task ShowStatusAsync(string message, CancellationToken token)
    {
        Statuses.Add(message);
        return Task.CompletedTask;
    }

    public Task ShowCommandPanelAsync(CancellationToken token)
    {
        CommandPanels++;
        return Task.CompletedTask;
    }

    public Task ShowHistoryPanelAsync(CancellationToken token)
    {
        HistoryPanels++;
        return Task.CompletedTask;
    }

    public Task ShowSettingsAsync(CancellationToken token)
    {
        SettingsPanels++;
        return Task.CompletedTask;
    }

    public Task<bool> ConfirmAsync(string message, CancellationToken token) => Task.FromResult(ConfirmResult);
}

internal sealed class FakeDownlink : ITerminalUiDownlink
{
    internal List<string> Pastes { get; } = new();
    internal List<string> Finds { get; } = new();
    internal List<(string Id, string? Input)> Marks { get; } = new();
    internal int Copies { get; private set; }
    internal int SelectAlls { get; private set; }
    internal int Clears { get; private set; }
    internal int Bottoms { get; private set; }
    internal int Finishes { get; private set; }

    public ValueTask PasteAsync(string text, CancellationToken token)
    {
        Pastes.Add(text);
        return ValueTask.CompletedTask;
    }

    public ValueTask CopySelectionAsync(CancellationToken token)
    {
        Copies++;
        return ValueTask.CompletedTask;
    }

    public ValueTask SelectAllAsync(CancellationToken token)
    {
        SelectAlls++;
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearViewAsync(CancellationToken token)
    {
        Clears++;
        return ValueTask.CompletedTask;
    }

    public ValueTask ScrollToBottomAsync(CancellationToken token)
    {
        Bottoms++;
        return ValueTask.CompletedTask;
    }

    public ValueTask FindAsync(string needle, CancellationToken token)
    {
        Finds.Add(needle);
        return ValueTask.CompletedTask;
    }

    public ValueTask EchoMarkAsync(string id, string? input, CancellationToken token)
    {
        Marks.Add((id, input));
        return ValueTask.CompletedTask;
    }

    public ValueTask EchoFinishAsync(CancellationToken token)
    {
        Finishes++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeCommandLibrary : ITerminalCommandLibrary
{
    internal List<string> Items { get; } = new();
    internal List<string> Remembered { get; } = new();

    public IReadOnlyList<string> History => Items;
    public IReadOnlyList<string> Snippets => Array.Empty<string>();

    public void Remember(string command) => Remembered.Add(command);
}

/// <summary>池测试用的最小视图。只实现 ITerminalView（**不**实现 ITerminalUiDownlink）。</summary>
internal sealed class FakePoolView : ITerminalView
{
    internal FakePoolView(string id, int generation)
    {
        Id = id;
        Generation = generation;
    }

    public string Id { get; }
    public int Generation { get; }
    public bool IsVisible { get; private set; } = true;
    internal bool Detached { get; private set; }
    internal bool Disposed { get; private set; }

    public void Attach(ITerminalBridge bridge) { }
    public void Detach() => Detached = true;
    public void Focus() { }
    public Task ReadyAsync(CancellationToken token) => Task.CompletedTask;

    public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8, long sequence, CancellationToken token) =>
        ValueTask.CompletedTask;

    public ValueTask ResetAsync(CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask RequestFitAsync(CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask SetConnectionAsync(bool canReconnect, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask ShowLineAsync(string text, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask ShowNoticeAsync(string text, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask SendStatusAsync(string text, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask ControlWrittenAsync(char control, CancellationToken token) => ValueTask.CompletedTask;

    public ValueTask ApplyAppearanceAsync(TerminalAppearance appearance, bool canReconnect, CancellationToken token) =>
        ValueTask.CompletedTask;

    public ValueTask ApplyTextAsync(TerminalViewText text, CancellationToken token) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeViewFactory : ITerminalViewFactory
{
    private readonly Dictionary<string, int> generations = new(StringComparer.Ordinal);

    internal List<FakePoolView> Views { get; } = new();
    internal List<string> Requests { get; } = new();

    /// <summary>该 tabId 的创建会抛 IOException（测试回滚/失败路径）。</summary>
    internal string? FailOn { get; set; }

    /// <summary>返回错误的 Id（测试池的 Id 校验）。</summary>
    internal bool ReturnWrongId { get; set; }

    /// <summary>永远返回代数 1（测试池的"代数必须递增"校验）。</summary>
    internal bool FreezeGeneration { get; set; }

    public Task<ITerminalView> CreateAsync(string tabId, CancellationToken token)
    {
        Requests.Add(tabId);
        if (string.Equals(FailOn, tabId, StringComparison.Ordinal))
            return Task.FromException<ITerminalView>(new IOException("工厂失败"));
        int generation = FreezeGeneration
            ? 1
            : generations.TryGetValue(tabId, out int previous) ? previous + 1 : 1;
        generations[tabId] = generation;
        var view = new FakePoolView(ReturnWrongId ? tabId + "-wrong" : tabId, generation);
        Views.Add(view);
        return Task.FromResult<ITerminalView>(view);
    }
}

internal sealed class FakeCommandSender
{
    /// <summary>控制字符（Ctrl+C / Ctrl+D 通道）。</summary>
    internal List<string> Sent { get; } = new();

    /// <summary>原始文本（controller.SendTextAsync 通道，**不**经过 bracketed paste）。</summary>
    internal List<string> Raw { get; } = new();

    internal bool Reject { get; set; }

    internal Task SendAsync(string text, CancellationToken token)
    {
        if (!Reject) Raw.Add(text);
        return Task.CompletedTask;
    }
}
