namespace ApexShell.Mobile.Security;

/// <summary>
/// 固定容量的趋势环形缓冲。**每个标签一个实例**，容量固定（默认 60 点 ≈ 3 分钟 @3s），
/// 满后覆盖最旧点，因此内存上限是 <c>Capacity × sizeof(MonitorPoint)</c>，与运行时长无关。
/// <para>
/// 线程安全：所有读写都在同一把 <c>lock</c> 内；<see cref="Snapshot"/> 返回数组副本，
/// 调用方（绘图器）拿到的视图不会被后台写线程撕裂。
/// </para>
/// </summary>
public sealed class MonitorHistoryRing
{
    public const int DefaultCapacity = 60;
    public const int MinCapacity = 2;
    public const int MaxCapacity = 1024;

    private readonly object gate = new();
    private readonly MonitorPoint[] buffer;
    private int start;
    private int count;

    public MonitorHistoryRing(int capacity = DefaultCapacity)
    {
        if (capacity < MinCapacity || capacity > MaxCapacity)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "趋势容量必须在 2..1024 之间。");
        buffer = new MonitorPoint[capacity];
    }

    public int Capacity => buffer.Length;

    public int Count
    {
        get { lock (gate) return count; }
    }

    public void Append(MonitorPoint point)
    {
        lock (gate)
        {
            if (count < buffer.Length)
            {
                buffer[(start + count) % buffer.Length] = point;
                count++;
                return;
            }
            buffer[start] = point;
            start = (start + 1) % buffer.Length;
        }
    }

    /// <summary>按时间顺序（最旧 → 最新）返回副本，长度 = <see cref="Count"/>。</summary>
    public MonitorPoint[] Snapshot()
    {
        lock (gate)
        {
            MonitorPoint[] copy = new MonitorPoint[count];
            for (int i = 0; i < count; i++) copy[i] = buffer[(start + i) % buffer.Length];
            return copy;
        }
    }

    public MonitorPoint? Latest
    {
        get
        {
            lock (gate)
            {
                if (count == 0) return null;
                return buffer[(start + count - 1) % buffer.Length];
            }
        }
    }

    /// <summary>清空（切标签/重连后新建标签时用）。容量不变，不重新分配。</summary>
    public void Reset()
    {
        lock (gate)
        {
            start = 0;
            count = 0;
            Array.Clear(buffer, 0, buffer.Length);
        }
    }
}
