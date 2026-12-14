// tests/MobileResilience/Fakes.cs（新增）
using ApexShell.Mobile.Security.Resilience;

/// <summary>
/// 可注入的等待：<see cref="Manual"/> = false 时"立即到期"（测曲线），
/// true 时挂起直到 <see cref="ReleaseAll"/>（测"网络恢复提前唤醒"）。
/// </summary>
internal sealed class FakeDelay
{
    private readonly object gate = new();
    private readonly List<TimeSpan> requested = new();
    private readonly List<TaskCompletionSource<bool>> pending = new();

    internal bool Manual { get; set; }

    internal IReadOnlyList<TimeSpan> Requested { get { lock (gate) return requested.ToArray(); } }

    internal int Count { get { lock (gate) return requested.Count; } }

    internal Task DelayAsync(TimeSpan delay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TaskCompletionSource<bool>? waiting = null;
        lock (gate)
        {
            requested.Add(delay);
            if (Manual)
            {
                waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(waiting);
            }
        }
        return waiting?.Task ?? Task.CompletedTask;
    }

    /// <summary>放行所有挂起的等待；返回放行个数。</summary>
    internal int ReleaseAll()
    {
        TaskCompletionSource<bool>[] copy;
        lock (gate)
        {
            copy = pending.ToArray();
            pending.Clear();
        }
        foreach (TaskCompletionSource<bool> item in copy) item.TrySetResult(true);
        return copy.Length;
    }

    internal void Clear()
    {
        lock (gate) requested.Clear();
    }
}

/// <summary>记录每个标签的重连次数，并按 <c>respond</c> 决定结果。</summary>
internal sealed class RecordingWorker : IReconnectWorker
{
    private readonly Func<string, int, ReconnectAttempt> respond;
    private readonly object gate = new();
    private readonly Dictionary<string, int> calls = new(StringComparer.Ordinal);

    internal RecordingWorker(Func<string, int, ReconnectAttempt>? respond = null) =>
        this.respond = respond ?? ((_, _) => ReconnectAttempt.Success);

    internal int Calls(string tabId)
    {
        lock (gate) return calls.TryGetValue(tabId, out int value) ? value : 0;
    }

    public Task<ReconnectAttempt> TryReconnectAsync(string tabId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int attempt;
        lock (gate)
        {
            calls.TryGetValue(tabId, out attempt);
            attempt++;
            calls[tabId] = attempt;
        }
        return Task.FromResult(respond(tabId, attempt));
    }
}

/// <summary>测试专用异常：让 <see cref="DisconnectClassifier"/> 的注入谓词可确定命中。</summary>
internal sealed class FakeAuthFailure(string message) : Exception(message);

// ── 生命周期端口替身（顺序可断言）────────────────────────────────────────────

internal sealed class RecordingTerminalPort : ITerminalLifecyclePort
{
    internal List<string> Calls { get; } = new();
    internal List<(string TabId, int Bytes)> Trims { get; } = new();

    public Task SuspendAllAsync(CancellationToken cancellationToken)
    {
        Calls.Add("suspend");
        return Task.CompletedTask;
    }

    public Task ResumeActiveAsync(CancellationToken cancellationToken)
    {
        Calls.Add("resume");
        return Task.CompletedTask;
    }

    public void EvictView(string tabId) => Calls.Add("evict:" + tabId);

    public void TrimHistory(string tabId, int targetBytes) => Trims.Add((tabId, targetBytes));
}

internal sealed class RecordingMonitorPort : IMonitorLifecyclePort
{
    internal List<string> Calls { get; } = new();

    public void SetForeground(bool foreground) => Calls.Add("foreground:" + foreground);

    public void SetScreenOn(bool screenOn) => Calls.Add("screen:" + screenOn);

    public void SetMeteredNetwork(bool metered) => Calls.Add("metered:" + metered);
}

internal sealed class RecordingSftpPort : ISftpLifecyclePort
{
    internal bool KeepAliveSupported { get; set; }
    internal bool IsTransferring { get; set; }
    internal int Aborts { get; private set; }
    internal int Flushes { get; private set; }
    internal List<string> Calls { get; } = new();

    public int AbortForBackground()
    {
        Aborts++;
        Calls.Add("abort");
        return 1;
    }

    public Task FlushAndCleanupAsync(CancellationToken cancellationToken)
    {
        Flushes++;
        Calls.Add("flush");
        return Task.CompletedTask;
    }
}

internal sealed class RecordingCredentialBoundary : ICredentialBoundary
{
    internal Func<string, bool> CanReconnect { get; set; } = static _ => true;
    internal int Clears { get; private set; }

    public bool CanReconnectWithoutPrompt(string tabId) => CanReconnect(tabId);

    public void ClearInMemorySecrets() => Clears++;
}

internal sealed class RecordingReconnectGate : ISshReconnectGate
{
    internal int Suspends { get; private set; }
    internal int Resumes { get; private set; }
    internal Func<string, bool>? Policy { get; private set; }

    public void SuspendForBackground() => Suspends++;

    public void ResumeFromForeground(Func<string, bool> canReconnectWithoutPrompt)
    {
        Resumes++;
        Policy = canReconnectWithoutPrompt;
    }
}

internal sealed class InlineDispatcher : IUiDispatcher
{
    internal bool MainThread { get; set; } = true;
    internal List<Action> Posted { get; } = new();
    internal List<Func<Task>> Invoked { get; } = new();

    public bool IsMainThread => MainThread;

    public void Post(Action action) => Posted.Add(action);

    /// <summary>
    /// 测试里"主线程"是同步执行（与 <see cref="MauiUiDispatcher"/> 在 UI 线程上的行为一致）；
    /// 非主线程时记录调用，由测试显式执行（用于断言"确实封送了"）。
    /// </summary>
    public async Task InvokeAsync(Func<Task> work)
    {
        if (MainThread) { await work().ConfigureAwait(false); return; }
        Invoked.Add(work);
        await work().ConfigureAwait(false);
    }
}
