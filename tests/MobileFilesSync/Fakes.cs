using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.FilesSyncChecks;

/// <summary>终端目录报告来源替身（T7 的 <see cref="ITerminalDirectorySource"/>）。</summary>
internal sealed class FakeDirectorySource : ITerminalDirectorySource
{
    public event Action<string>? WorkingDirectoryChanged;

    public event Action<string, string>? PromptPathChanged;

    internal void Cwd(string path) => WorkingDirectoryChanged?.Invoke(path);

    internal void Prompt(string user, string path) => PromptPathChanged?.Invoke(user, path);
}

/// <summary>用户输入观察点替身（T7 的 <see cref="ITerminalInputSignal"/>）。</summary>
internal sealed class FakeInputSignal : ITerminalInputSignal
{
    public event Action? UserInputSent;

    internal void Type() => UserInputSent?.Invoke();
}

/// <summary>终端写入通道替身（T7 的 <see cref="ITerminalCdSink"/>）：记录每一条注入。</summary>
internal sealed class FakeCdSink : ITerminalCdSink
{
    public bool Connected { get; set; } = true;

    public bool InAlternateScreen { get; set; }

    public List<string> Sent { get; } = [];

    public Task SendTextAsync(string text, CancellationToken token)
    {
        if (!Connected) throw new IOException("连接已断开。");
        Sent.Add(text);
        return Task.CompletedTask;
    }
}
