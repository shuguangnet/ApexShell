// src/MobileSecurity/Terminal/TerminalOutputPump.cs（新增）
namespace ApexShell.Mobile.Security;

public sealed record TerminalOutputPumpOptions
{
    public static TerminalOutputPumpOptions Default { get; } = new();

    /// <summary>单条消息的字节上限（与桌面 <c>TerminalOutputWindow.ChunkBytes</c> 一致）。</summary>
    public int ChunkBytes { get; init; } = TerminalOutputWindow.ChunkBytes;

    public int MaxChunks { get; init; } = TerminalOutputWindow.MaxChunks;
    public int MaxBytes { get; init; } = TerminalOutputWindow.MaxBytes;
    public int HistoryCapacityBytes { get; init; } = TerminalHistoryBuffer.DefaultCapacityBytes;

    /// <summary>等待一条 <c>outputAck</c> 的上限；超时后先做活性探测，再决定是否重建。</summary>
    public TimeSpan RendererTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>活性探测（空 <c>output</c> + 非 0 sequence）的等待上限。</summary>
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);
}

public enum TerminalRecoveryReason
{
    /// <summary>在途块超过 <see cref="TerminalOutputPumpOptions.RendererTimeout"/> 且活性探测失败。</summary>
    StalledRenderer,

    /// <summary>视图写消息时抛异常（页面已被销毁/导航走）。</summary>
    ViewLost,

    /// <summary>视图可见性从后台恢复，需要追赶历史。</summary>
    ResumeFromBackground,
}

/// <summary>
/// 输出泵。它是 <c>TerminalSession.ReadAsync</c> 的 <c>output</c> 回调实现：
/// 切块 → 记历史 → 按当前视图推流 → 用 ACK 驱动背压。
/// <para>
/// 设计要点：<b>视图不存在/不可见时绝不阻塞 SSH 读循环</b>，字节只进历史。
/// 这样后台标签、系统回收、白屏重建都不会把反压打到服务器，恢复时用历史追赶。
/// </para>
/// </summary>
public sealed class TerminalOutputPump
{
    private readonly ITerminalViewSlot slot;
    private readonly TerminalOutputWindow window;
    private readonly TerminalHistoryBuffer history;
    private readonly Utf8Framer framer;
    private readonly TimeSpan rendererTimeout;
    private readonly TimeSpan probeTimeout;
    private readonly Func<TerminalRecoveryReason, CancellationToken, Task>? recover;
    private readonly object gate = new();

    // 输出串行门：所有"向 view 写字节"的动作（实时推流与历史回放）都必须经过它。
    // 没有它，ReplayAsync 与 ReadLoop 的 WriteAsync 会并发向同一个 xterm 写入，
    // 造成"回放历史 + 实时新包"交错、重复或乱序（第 1 轮评审阻断项 4）。
    private readonly SemaphoreSlim outputGate = new(1, 1);
    private TaskCompletionSource? probeWaiter;
    private long probeSequence;
    private volatile bool suspended;
    private volatile bool closed;

    public TerminalOutputPump(
        ITerminalViewSlot slot,
        TerminalOutputPumpOptions? options = null,
        Func<TerminalRecoveryReason, CancellationToken, Task>? recover = null)
    {
        this.slot = slot ?? throw new ArgumentNullException(nameof(slot));
        TerminalOutputPumpOptions settings = options ?? TerminalOutputPumpOptions.Default;
        if (settings.ChunkBytes is < Utf8Framer.MaxUtf8Sequence or > 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(options), settings.ChunkBytes, "ChunkBytes 超出允许范围。");
        if (settings.MaxChunks is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(options), settings.MaxChunks, "MaxChunks 超出允许范围。");
        if (settings.MaxBytes < settings.ChunkBytes)
            throw new ArgumentOutOfRangeException(nameof(options), settings.MaxBytes, "MaxBytes 必须不小于 ChunkBytes。");
        if (settings.RendererTimeout <= TimeSpan.Zero || settings.ProbeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "超时必须为正。");

        window = new TerminalOutputWindow(settings.MaxChunks, settings.MaxBytes);
        history = new TerminalHistoryBuffer(settings.HistoryCapacityBytes);
        framer = new Utf8Framer(settings.ChunkBytes);
        rendererTimeout = settings.RendererTimeout;
        probeTimeout = settings.ProbeTimeout;
        this.recover = recover;
    }

    public TerminalOutputWindow Window => window;
    public TerminalHistoryBuffer History => history;
    public bool Suspended => suspended;

    /// <summary>暂停推流（只记历史）。恢复由控制器在回放后调用 <see cref="Resume"/>。</summary>
    public void Suspend() => suspended = true;

    public void Resume() => suspended = false;

    /// <summary>新会话：历史和窗口一起重置（旧会话的 ACK 不会污染新会话）。</summary>
    public void Clear()
    {
        history.Clear();
        window.Reset();
    }

    /// <summary><c>TerminalSession.ReadAsync</c> 的 output 回调。由 Core 串行 await，因此天然单写者。</summary>
    /// <remarks>
    /// 每个块都在 <see cref="outputGate"/> 内完成"记录历史 + 写视图"，与 <see cref="ReplayAsync"/> 互斥。
    /// 回放期间到达的实时字节会**阻塞在门外**（不是被丢弃），回放结束后按原顺序补上；
    /// 这样既不会插队、也不会丢增量。背压等待与恢复调用放在门外，避免与回放/恢复互相等锁。
    /// </remarks>
    public async Task WriteAsync(ReadOnlyMemory<byte> utf8, CancellationToken token)
    {
        if (closed) throw new ObjectDisposedException(nameof(TerminalOutputPump));
        token.ThrowIfCancellationRequested();
        foreach (byte[] chunk in framer.Split(utf8))
        {
            Task? room = null;
            bool viewLost = false;
            await outputGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                history.Append(chunk);
                if (TryCurrent(out ITerminalView view))
                {
                    long sequence = window.NextSequence();
                    room = window.Posted(sequence, chunk.Length);
                    try
                    {
                        await view.WriteAsync(chunk, sequence, token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        viewLost = true;
                    }
                }
            }
            finally
            {
                outputGate.Release();
            }

            // 恢复与背压等待必须在门外：RecoverAsync 会调 recover → ReplayAsync，
            // 而 ReplayAsync 需要同一把 outputGate（门内调用会死锁）。
            if (viewLost)
            {
                await RecoverAsync(TerminalRecoveryReason.ViewLost, token).ConfigureAwait(false);
                continue;
            }
            if (room is { IsCompletedSuccessfully: false })
                await AwaitRoomAsync(room, token).ConfigureAwait(false);
        }
    }

    /// <summary>回放（不记历史）：先 reset，再按快照逐块写，最后请求 fit。</summary>
    /// <remarks>
    /// 全程持有 <see cref="outputGate"/>：回放与实时推流严格串行，且回放期间**不改变** <see cref="Suspended"/>。
    /// 回放内的额度等待只用 <c>WaitAsync(rendererTimeout)</c>，超时直接抛给控制器（不在门内调 recover，避免死锁）。
    /// </remarks>
    public async Task ReplayAsync(TerminalReplay replay, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(replay);
        await outputGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ITerminalView view = slot.View ?? throw new InvalidOperationException("当前没有可回放的终端视图。");
            window.Reset();                        // 旧 ACK 作废（epoch++），新块从新序号开始。
            await view.ResetAsync(token).ConfigureAwait(false);
            foreach (byte[] block in replay.Blocks)
            {
                token.ThrowIfCancellationRequested();
                long sequence = window.NextSequence();
                Task room = window.Posted(sequence, block.Length);
                await view.WriteAsync(block, sequence, token).ConfigureAwait(false);
                if (!room.IsCompletedSuccessfully)
                    await room.WaitAsync(rendererTimeout, token).ConfigureAwait(false);
            }
            await view.RequestFitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            outputGate.Release();
        }
    }

    /// <summary>上行 <c>outputAck</c> 的入口（累积确认 + 唤醒活性探测）。</summary>
    public void Acknowledge(long sequence)
    {
        window.Acknowledge(sequence);
        TaskCompletionSource? waiter = null;
        lock (gate)
        {
            if (probeWaiter is not null && sequence >= probeSequence)
            {
                waiter = probeWaiter;
                probeWaiter = null;
            }
        }
        waiter?.TrySetResult();
    }

    /// <summary>
    /// 活性探测：发一条空 <c>output</c>（非 0 sequence）。<c>terminal.js:255-267</c> 的
    /// <c>outputParsed</c> 会立刻回一条 <c>outputAck</c>，因此它能区分「页面死亡」与「页面只是慢」。
    /// </summary>
    public async Task<bool> ProbeAsync(CancellationToken token)
    {
        if (!TryCurrent(out ITerminalView view)) return false;
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence = window.NextSequence();
        lock (gate)
        {
            probeWaiter = waiter;
            probeSequence = sequence;
        }
        try
        {
            _ = window.Posted(sequence, 0);    // 让 lastPosted 接受这条 ACK（0 字节不占容量）。
            await view.WriteAsync(ReadOnlyMemory<byte>.Empty, sequence, token).ConfigureAwait(false);
            await waiter.Task.WaitAsync(probeTimeout, token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(probeWaiter, waiter)) probeWaiter = null;
            }
        }
    }

    public void Close()
    {
        closed = true;
        window.Close();
        TaskCompletionSource? waiter;
        lock (gate)
        {
            waiter = probeWaiter;
            probeWaiter = null;
        }
        waiter?.TrySetCanceled();
    }

    private bool TryCurrent(out ITerminalView view)
    {
        ITerminalView? current = slot.View;
        if (current is null || suspended || !current.IsVisible)
        {
            view = null!;
            return false;
        }
        view = current;
        return true;
    }

    private async Task AwaitRoomAsync(Task room, CancellationToken token)
    {
        try
        {
            await room.WaitAsync(rendererTimeout, token).ConfigureAwait(false);
            return;
        }
        catch (TimeoutException)
        {
            // 页面可能只是慢（大输出），先探测；探测成功说明还活着，继续等下一轮额度。
        }
        token.ThrowIfCancellationRequested();
        if (await ProbeAsync(token).ConfigureAwait(false)) return;
        await RecoverAsync(TerminalRecoveryReason.StalledRenderer, token).ConfigureAwait(false);
    }

    private async Task RecoverAsync(TerminalRecoveryReason reason, CancellationToken token)
    {
        if (recover is null) return;
        suspended = true;
        try
        {
            await recover(reason, token).ConfigureAwait(false);
        }
        finally
        {
            // 恢复失败时保持 suspended：后续输出只进历史，绝不阻塞 SSH 会话。
            token.ThrowIfCancellationRequested();
        }
    }
}
