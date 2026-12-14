// src/MobileSecurity/Terminal/TerminalOutputWindow.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 终端输出的在途窗口（桌面 <c>SessionPane.Output.cs:11</c> 的语义等价重写）。
/// 线程安全：<see cref="Posted"/> 由 SSH 读线程调用，<see cref="Acknowledge"/> 由 WebView 桥线程调用。
/// <para>
/// 序号布局：<c>(epoch &lt;&lt; 32) | counter</c>。epoch 让"重建后迟到的 ACK"无法释放新页面的额度，
/// 且总值 &lt; 2^53（JS number 精确表示），因此不需要修改 <c>terminal.js</c>。
/// </para>
/// </summary>
public sealed class TerminalOutputWindow
{
    public const int ChunkBytes = 24 * 1024;
    public const int MaxBytes = 128 * 1024;
    public const int MaxChunks = 8;
    public const int SequenceBits = 32;
    private const long CounterMask = (1L << SequenceBits) - 1;

    private readonly object gate = new();
    private readonly Queue<(long Sequence, int Length)> pending = new();
    private readonly int maxChunks;
    private readonly int maxBytes;
    private int bytes;
    private long lastPosted;
    private long counter;
    private int epoch;
    private TaskCompletionSource? space;
    private bool closed;

    public TerminalOutputWindow(int maxChunks = MaxChunks, int maxBytes = MaxBytes)
    {
        if (maxChunks is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(maxChunks));
        if (maxBytes < ChunkBytes || maxBytes > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        this.maxChunks = maxChunks;
        this.maxBytes = maxBytes;
    }

    public int Epoch { get { lock (gate) return epoch; } }
    public int PendingChunks { get { lock (gate) return pending.Count; } }
    public int PendingBytes { get { lock (gate) return bytes; } }
    public bool Idle { get { lock (gate) return pending.Count == 0; } }
    public long LastPosted { get { lock (gate) return lastPosted; } }

    /// <summary>窗口是否还有空间（在 lock 外读会被视为瞬时快照，仅用于诊断）。</summary>
    public bool HasSpace { get { lock (gate) return HasSpaceLocked; } }

    private bool HasSpaceLocked => !closed && pending.Count < maxChunks && bytes <= maxBytes - ChunkBytes;

    /// <summary>分配下一个序号（同 epoch 内单调）。</summary>
    public long NextSequence()
    {
        TaskCompletionSource? released = null;
        long sequence;
        lock (gate)
        {
            counter++;
            if (counter > CounterMask)
            {
                // 2^32 块之后：换 epoch 并丢弃挂账（理论上不可达，但不得永久挂住读线程）。
                epoch++;
                counter = 1;
                pending.Clear();
                bytes = 0;
                lastPosted = (long)epoch << SequenceBits;
                released = space;
                space = null;
            }
            sequence = ((long)epoch << SequenceBits) | counter;
        }
        released?.TrySetResult();
        return sequence;
    }

    /// <summary>记账并返回"窗口还有空间"的等待任务（有空间时返回已完成任务）。</summary>
    public Task Posted(long sequence, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        lock (gate)
        {
            if (closed) return Task.CompletedTask;
            pending.Enqueue((sequence, length));
            bytes += length;
            lastPosted = sequence;
            if (HasSpaceLocked) return Task.CompletedTask;
            // 共享同一个等待任务：窗口满时的多次 Posted（含活性探测的 0 字节块）必须在
            // 同一批 ACK 后一起被唤醒；若每次新建 TCS，先前的等待者会永久挂起。
            space ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return space.Task;
        }
    }

    /// <summary>累积确认：释放所有 <c>Sequence &lt;= sequence</c> 的额度。异代/未来序号直接忽略。</summary>
    public void Acknowledge(long sequence)
    {
        TaskCompletionSource? released = null;
        lock (gate)
        {
            int ackEpoch = (int)(sequence >> SequenceBits);
            if (ackEpoch != epoch) return;
            if (sequence > lastPosted) return;
            while (pending.TryPeek(out var next) && next.Sequence <= sequence)
                bytes -= pending.Dequeue().Length;
            if (space is not null && HasSpaceLocked)
            {
                released = space;
                space = null;
            }
        }
        released?.TrySetResult();
    }

    /// <summary>视图重建边界：作废所有在途额度，递增 epoch。旧 ACK 从此无效。</summary>
    public void Reset()
    {
        TaskCompletionSource? released;
        lock (gate)
        {
            epoch++;
            counter = 0;
            pending.Clear();
            bytes = 0;
            lastPosted = (long)epoch << SequenceBits;
            released = space;
            space = null;
        }
        released?.TrySetResult();
    }

    public void Close()
    {
        TaskCompletionSource? released;
        lock (gate)
        {
            closed = true;
            released = space;
            space = null;
        }
        released?.TrySetResult();
    }
}
