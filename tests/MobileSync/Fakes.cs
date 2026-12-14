using System.Text;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.SyncChecks;

// ─────────────────────────────────────────────────────────────────────────────
// A. T7 专属替身（纯 T7 契约，不依赖 T5/T6 具体类型）
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>可手动推进的时钟（不依赖真实时间）。</summary>
internal sealed class FakeClock
{
    internal long Now { get; set; }

    internal long Read() => Now;

    internal void Advance(long milliseconds) => Now += milliseconds;
}

/// <summary>T8 的 SFTP 浏览面板替身。</summary>
internal sealed class FakeNavigator : ISftpDirectoryNavigator
{
    internal FakeNavigator(string? home, string? current)
    {
        HomeDirectory = home;
        CurrentDirectory = current;
    }

    public string? CurrentDirectory { get; private set; }
    public string? HomeDirectory { get; }

    /// <summary>是否接受导航（false = 目录不存在/无权限）。</summary>
    internal bool Accept { get; set; } = true;

    internal List<string> Requests { get; } = new();
    internal List<SftpNavigationOrigin> Origins { get; } = new();

    public Task<bool> NavigateAsync(string absolutePath, SftpNavigationOrigin origin, CancellationToken token)
    {
        Requests.Add(absolutePath);
        Origins.Add(origin);
        if (!Accept) return Task.FromResult(false);
        CurrentDirectory = absolutePath;
        return Task.FromResult(true);
    }
}

/// <summary>T5 controller 的写入通道替身。</summary>
internal sealed class FakeCdSink : ITerminalCdSink
{
    public bool Connected { get; set; } = true;
    public bool InAlternateScreen { get; set; }
    public List<string> Sent { get; } = new();
    public bool ThrowOnSend { get; set; }

    public Task SendTextAsync(string text, CancellationToken token)
    {
        if (ThrowOnSend) throw new IOException("connection lost");
        Sent.Add(text);
        return Task.CompletedTask;
    }
}

/// <summary>T6 router 的目录事件替身。</summary>
internal sealed class FakeDirectorySource : ITerminalDirectorySource
{
    public event Action<string>? WorkingDirectoryChanged;
    public event Action<string, string>? PromptPathChanged;

    internal void Report(string path) => WorkingDirectoryChanged?.Invoke(path);

    internal void ReportPrompt(string user, string path) => PromptPathChanged?.Invoke(user, path);
}

/// <summary>T5 controller 的输入事件替身。</summary>
internal sealed class FakeInputSignal : ITerminalInputSignal
{
    public event Action? UserInputSent;

    internal void Fire() => UserInputSent?.Invoke();
}

/// <summary>一个标签的四件套，方便测试里反复装配。</summary>
internal sealed class TabFixture
{
    internal TabFixture(string tabId, string? home, string? current, string? loginUser = null)
    {
        TabId = tabId;
        Navigator = new FakeNavigator(home, current);
        Sink = new FakeCdSink();
        Directories = new FakeDirectorySource();
        Input = new FakeInputSignal();
        Binding = new TerminalSyncBinding(TabId, Directories, Input, Sink, Navigator, loginUser);
    }

    internal string TabId { get; }
    internal FakeNavigator Navigator { get; }
    internal FakeCdSink Sink { get; }
    internal FakeDirectorySource Directories { get; }
    internal FakeInputSignal Input { get; }
    internal TerminalSyncBinding Binding { get; }
}

// ─────────────────────────────────────────────────────────────────────────────
// B. T5/T6 的真实替身（逐字复制 T5 §4.3/§4.10 与 T6 §4.3）
//
//    为什么要在 T7 的工程里再放一份：T5 的 tests/MobileTerminal 与 T6 的
//    tests/MobileInteraction 是**不同程序集**，internal 类型不可跨工程引用。
//    复制而不是 new 一个假 controller/router —— 后者的成员在真实程序集里不存在，
//    会立刻 CS1061/CS1729（评审阻断项 4）。
// ─────────────────────────────────────────────────────────────────────────────

internal sealed class FakeChannel : ITerminalChannel
{
    private readonly List<string> sent = new();
    private readonly List<TerminalSize> sizes = new();
    private Func<ReadOnlyMemory<byte>, Task>? output;
    private TaskCompletionSource? readDone;

    internal IReadOnlyList<string> Sent { get { lock (sent) return sent.ToArray(); } }
    internal IReadOnlyList<TerminalSize> Sizes { get { lock (sent) return sizes.ToArray(); } }
    internal bool Disposed { get; private set; }
    internal TerminalSize LastSize { get; private set; }
    internal int ResizeCalls { get; private set; }
    internal bool RejectInput { get; set; }

    public bool TrySend(string text)
    {
        lock (sent) sent.Add(text);
        return !RejectInput;
    }

    public Task SendControlAsync(char control)
    {
        lock (sent) sent.Add(control.ToString());
        return Task.CompletedTask;
    }

    public void Resize(TerminalSize size)
    {
        LastSize = size;
        ResizeCalls++;
        lock (sent) sizes.Add(size);
    }

    public Task ReadAsync(Func<ReadOnlyMemory<byte>, Task> output, CancellationToken token)
    {
        this.output = output;
        readDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return readDone.Task;
    }

    internal Task PushAsync(string text) => PushAsync(Encoding.UTF8.GetBytes(text));

    internal async Task PushAsync(byte[] bytes)
    {
        Func<ReadOnlyMemory<byte>, Task>? current = output
            ?? throw new InvalidOperationException("ReadAsync 尚未开始。");
        await current(bytes).ConfigureAwait(false);
    }

    internal void Complete() => readDone?.TrySetResult();
    internal void Fail(Exception error) => readDone?.TrySetException(error);

    public void Dispose()
    {
        Disposed = true;
        readDone?.TrySetResult();
    }
}

internal sealed class FakeView : ITerminalView
{
    private readonly List<(byte[] Bytes, long Sequence)> writes = new();
    private readonly List<string> lines = new();
    private readonly List<string> notices = new();
    private readonly List<string> statuses = new();
    private readonly List<char> controlWritten = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal FakeView(string id = "tab-1", int generation = 1)
    {
        Id = id;
        Generation = generation;
    }

    public string Id { get; }
    public int Generation { get; }
    public bool IsVisible { get; set; } = true;
    internal ITerminalBridge? Bridge { get; private set; }
    internal bool AutoAck { get; set; } = true;

    internal bool ResetSeen { get; private set; }
    internal int FitRequests { get; private set; }
    internal int Resets { get; private set; }
    internal TerminalAppearance? Appearance { get; private set; }
    internal TerminalViewText? Text { get; private set; }
    internal bool Detached { get; private set; }

    internal IReadOnlyList<(byte[] Bytes, long Sequence)> Writes { get { lock (writes) return writes.ToArray(); } }
    internal IReadOnlyList<string> Lines { get { lock (lines) return lines.ToArray(); } }
    internal IReadOnlyList<string> Notices { get { lock (notices) return notices.ToArray(); } }
    internal IReadOnlyList<string> Statuses { get { lock (statuses) return statuses.ToArray(); } }
    internal IReadOnlyList<char> ControlWritten { get { lock (controlWritten) return controlWritten.ToArray(); } }

    internal string OutputText => Encoding.UTF8.GetString(Writes.SelectMany(write => write.Bytes).ToArray());

    public void Attach(ITerminalBridge bridge) => Bridge = bridge;
    public void Detach() => Bridge = null;
    public void Focus() { }
    internal void MarkReady() => ready.TrySetResult();
    public Task ReadyAsync(CancellationToken token) => ready.Task.WaitAsync(token);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8, long sequence, CancellationToken token)
    {
        lock (writes) writes.Add((utf8.ToArray(), sequence));
        if (AutoAck) Bridge?.OnOutputAck(this, sequence);
        return ValueTask.CompletedTask;
    }

    public ValueTask ResetAsync(CancellationToken token)
    {
        ResetSeen = true;
        Resets++;
        return ValueTask.CompletedTask;
    }

    public ValueTask RequestFitAsync(CancellationToken token)
    {
        FitRequests++;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetConnectionAsync(bool canReconnect, CancellationToken token) => ValueTask.CompletedTask;

    public ValueTask ShowLineAsync(string text, CancellationToken token)
    {
        lock (lines) lines.Add(text);
        return ValueTask.CompletedTask;
    }

    public ValueTask ShowNoticeAsync(string text, CancellationToken token)
    {
        lock (notices) notices.Add(text);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendStatusAsync(string text, CancellationToken token)
    {
        lock (statuses) statuses.Add(text);
        return ValueTask.CompletedTask;
    }

    public ValueTask ControlWrittenAsync(char control, CancellationToken token)
    {
        lock (controlWritten) controlWritten.Add(control);
        return ValueTask.CompletedTask;
    }

    public ValueTask ApplyAppearanceAsync(TerminalAppearance appearance, bool canReconnect, CancellationToken token)
    {
        Appearance = appearance;
        return ValueTask.CompletedTask;
    }

    public ValueTask ApplyTextAsync(TerminalViewText text, CancellationToken token)
    {
        Text = text;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Detached = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeFactory : ITerminalChannelFactory
{
    internal FakeChannel Channel { get; } = new();
    internal Exception? Failure { get; set; }
    internal int Calls { get; private set; }
    internal TerminalConnectionRequest? LastRequest { get; private set; }
    internal TerminalSize LastSize { get; private set; }

    public Task<ITerminalChannel> OpenAsync(
        TerminalConnectionRequest request,
        TerminalSize size,
        Func<HostIdentity, string?, HostKeyDecision> approve,
        CancellationToken token)
    {
        Calls++;
        LastRequest = request;
        LastSize = size;
        return Failure is not null
            ? Task.FromException<ITerminalChannel>(Failure)
            : Task.FromResult<ITerminalChannel>(Channel);
    }
}

internal sealed class FakeUi : ITerminalUiCommands
{
    internal List<string> Calls { get; } = new();

    public void ShowCopy(string selection) => Calls.Add("copy:" + selection);
    public void ShowCommand() => Calls.Add("command");
    public void ShowHistory() => Calls.Add("history");
    public void ShowDraftPaste() => Calls.Add("draftPaste");
    public void ShowPaste() => Calls.Add("paste");
    public void ShowTerminalMenu(bool hasSelection) => Calls.Add("menu:" + hasSelection);
    public void ShowInputRejected() => Calls.Add("rejected");
    public void RunShortcut(string action) => Calls.Add("shortcut:" + action);
    public void UpdateWorkingDirectory(string path) => Calls.Add("cwd:" + path);
    public void UpdatePromptPath(string user, string path) => Calls.Add("prompt:" + user + "@" + path);
}

internal sealed class FakeClipboard : ITerminalClipboard
{
    internal string? Text { get; set; }
    internal int Writes { get; private set; }

    public Task<string?> ReadTextAsync(CancellationToken token) => Task.FromResult(Text);

    public Task WriteTextAsync(string text, CancellationToken token)
    {
        Text = text;
        Writes++;
        return Task.CompletedTask;
    }
}

internal sealed class FakeUiHost : ITerminalUiHost
{
    internal List<string> Statuses { get; } = new();

    public Task<string?> AskTextAsync(string title, string? seed, CancellationToken token) =>
        Task.FromResult<string?>(null);

    public Task<TerminalDraftResult> ShowDraftAsync(string? seed, CancellationToken token) =>
        Task.FromResult(new TerminalDraftResult(false, string.Empty, false));

    public Task<TerminalMenuAction?> ShowMenuAsync(IReadOnlyList<TerminalMenuItem> items, CancellationToken token) =>
        Task.FromResult<TerminalMenuAction?>(null);

    public Task ShowStatusAsync(string message, CancellationToken token)
    {
        Statuses.Add(message);
        return Task.CompletedTask;
    }

    public Task ShowCommandPanelAsync(CancellationToken token) => Task.CompletedTask;
    public Task ShowHistoryPanelAsync(CancellationToken token) => Task.CompletedTask;
    public Task ShowSettingsAsync(CancellationToken token) => Task.CompletedTask;
    public Task<bool> ConfirmAsync(string message, CancellationToken token) => Task.FromResult(true);
}

/// <summary>与 T5 §4.10 同名同形：构造 <c>TerminalConnectionRequest</c> 的最小夹具。</summary>
internal static class Fixture
{
    internal static ServerProfile Server(string host = "example.com", ProtocolKind protocol = ProtocolKind.Ssh) =>
        new(Guid.NewGuid(), "测试主机", host, 22, "root", Protocol: protocol);

    internal static TerminalConnectionRequest Request(ServerProfile server) => new(server, "secret");
}
