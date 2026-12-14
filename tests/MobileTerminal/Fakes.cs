// tests/MobileTerminal/Fakes.cs（新增）
using System.Text;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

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

    /// <summary>非 null 时 <see cref="WriteAsync"/> 会阻塞到它完成（测试回放与实时推流的并发）。</summary>
    internal TaskCompletionSource? WriteGate { get; set; }

    internal bool ResetSeen { get; private set; }
    internal int FitRequests { get; private set; }
    internal int Resets { get; private set; }
    internal TerminalAppearance? Appearance { get; private set; }
    internal TerminalViewText? Text { get; private set; }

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

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> utf8, long sequence, CancellationToken token)
    {
        lock (writes) writes.Add((utf8.ToArray(), sequence));
        if (WriteGate is { } gate) await gate.Task.WaitAsync(token).ConfigureAwait(false);
        if (AutoAck) Bridge?.OnOutputAck(this, sequence);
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

    internal bool Detached { get; private set; }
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

internal sealed class FakeCredentials : ISshCredentials
{
    private readonly Dictionary<Guid, string> values = new();

    public string? Read(ServerProfile server) => values.TryGetValue(server.Id, out string? value) ? value : null;
    public void Save(ServerProfile server, string secret) => values[server.Id] = secret;
    public void Forget(ServerProfile server) => values.Remove(server.Id);
    internal int Count => values.Count;
}

internal sealed class FakePrompt : ITerminalHostKeyPrompt
{
    internal HostKeyDecision Decision { get; set; } = HostKeyDecision.Save;
    internal int Calls { get; private set; }
    internal HostIdentity? Identity { get; private set; }
    internal string? Previous { get; private set; }

    /// <summary>模拟"用户确认期间页面关闭/会话取消"。</summary>
    internal CancellationTokenSource? CancelOnConfirm { get; set; }

    public HostKeyDecision Confirm(HostIdentity identity, string? previousFingerprint, CancellationToken token)
    {
        Calls++;
        Identity = identity;
        Previous = previousFingerprint;
        CancelOnConfirm?.Cancel();
        return Decision;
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

internal sealed class FakeJumpOpener : ITerminalJumpOpener
{
    internal int Calls { get; private set; }
    internal ServerProfile? Destination { get; private set; }
    internal ServerProfile? Jump { get; private set; }
    internal string? Secret { get; private set; }
    internal Exception? Failure { get; set; }
    internal SshRoute? Route { get; set; }

    public Task<SshRoute> OpenAsync(ServerProfile destination, ServerProfile jump, string secret,
        Func<HostIdentity, string?, HostKeyDecision> approve, CancellationToken token)
    {
        Calls++;
        Destination = destination;
        Jump = jump;
        Secret = secret;
        if (Failure is not null) return Task.FromException<SshRoute>(Failure);
        return Task.FromResult(Route ?? new SshRoute("proxy-secret"));
    }
}

internal sealed class FakeProxyPrompt : ITerminalProxyPasswordPrompt
{
    internal string? Password { get; set; } = "proxy-password";
    internal int Calls { get; private set; }
    internal RouteSettings? LastRoute { get; private set; }

    public string? Ask(ServerProfile server, RouteSettings route, CancellationToken token)
    {
        Calls++;
        LastRoute = route;
        return Password;
    }
}

internal sealed class FakeDisposable : IDisposable
{
    internal int DisposeCalls { get; private set; }
    public void Dispose() => DisposeCalls++;
}

internal static class Fixture
{
    internal static ServerProfile Server(string host = "example.com", ProtocolKind protocol = ProtocolKind.Ssh) =>
        new(Guid.NewGuid(), "测试主机", host, 22, "root", Protocol: protocol);

    internal static ServerProfile RdpServer() =>
        new(Guid.NewGuid(), "RDP", "example.com", 3389, "root", Protocol: ProtocolKind.Rdp);

    internal static HostIdentity Host(string fingerprint = "SHA256:abc123") =>
        new("example.com", 22, "ssh-ed25519", fingerprint);

    internal static TerminalConnectionRequest Request(ServerProfile server, bool remember = false,
        Workspace? workspace = null) =>
        new(server, "secret", remember, workspace);

    internal static ServerProfile JumpServer(string host = "jump.example.com") =>
        new(Guid.NewGuid(), "跳板机", host, 22, "jump");

    internal static ServerProfile ServerWithRoute(RouteKind kind, Guid? jumpId = null, string user = "")
    {
        RouteSettings route = kind == RouteKind.Jump
            ? new RouteSettings(RouteKind.Jump, JumpId: jumpId)
            : new RouteSettings(kind, Host: "proxy.example.com", Port: 1080, User: user);
        return new ServerProfile(Guid.NewGuid(), "目标机", "target.example.com", 22, "root", Route: route);
    }

    internal static Workspace WorkspaceWith(params ServerProfile[] servers) => new() { Servers = [.. servers] };
}
