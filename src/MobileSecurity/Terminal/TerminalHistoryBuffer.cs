// src/MobileSecurity/Terminal/TerminalHistoryBuffer.cs（新增）
using System.Text;

namespace ApexShell.Mobile.Security;

/// <summary>一次回放的字节块序列（每块 &lt;= 24KB，块内是完整 UTF-8）。</summary>
public sealed class TerminalReplay
{
    public static TerminalReplay Empty { get; } = new(Array.Empty<byte[]>(), 0, false, false);

    public TerminalReplay(IReadOnlyList<byte[]> blocks, int bytes, bool truncatedHead, bool restoreAlternateScreen)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        Blocks = blocks;
        Bytes = bytes;
        TruncatedHead = truncatedHead;
        RestoreAlternateScreen = restoreAlternateScreen;
    }

    /// <summary>prefix + 历史段 + suffix，按序发送（对应 <c>terminal.js</c> 的 N 条 <c>output</c>）。</summary>
    public IReadOnlyList<byte[]> Blocks { get; }

    /// <summary>历史字节数（不含 prefix/suffix）。</summary>
    public int Bytes { get; }

    /// <summary>历史头部是否已被环形淘汰（用于"历史已截断"提示，T6 可读）。</summary>
    public bool TruncatedHead { get; }

    /// <summary>快照时是否处于 alternate screen（重建后要补 <c>?1049h</c>，见 §2.7）。</summary>
    public bool RestoreAlternateScreen { get; }
}

/// <summary>
/// 有界环形历史。线程安全（SSH 读线程 Append，UI 线程 Snapshot）。
/// <para>
/// 不存"行"只存"字节段"：ANSI 序列无法按行安全切分（一行内可能有几十个 SGR），
/// 按 Ground 边界切段是唯一既保留颜色又保证回放合法的方式。
/// </para>
/// </summary>
public sealed class TerminalHistoryBuffer
{
    public const int DefaultCapacityBytes = 512 * 1024;
    public const int MinCapacityBytes = 32 * 1024;
    public const int MaxCapacityBytes = 4 * 1024 * 1024;
    public const int ReplayChunkBytes = 24 * 1024;

    private static readonly byte[] Suffix = Encoding.UTF8.GetBytes("\u001b[0m");

    private readonly object gate = new();
    private readonly Queue<byte[]> segments = new();
    private readonly AnsiScreenTracker tracker = new();
    private readonly List<AnsiCut> cuts = new();
    private readonly int capacity;
    private int bytes;
    private long trimmed;
    private byte[] partial = Array.Empty<byte>();

    public TerminalHistoryBuffer(int capacityBytes = DefaultCapacityBytes)
    {
        if (capacityBytes is < MinCapacityBytes or > MaxCapacityBytes)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), capacityBytes,
                $"历史缓冲容量必须在 {MinCapacityBytes} 到 {MaxCapacityBytes} 字节之间。");
        capacity = capacityBytes;
    }

    public int Capacity => capacity;

    /// <summary>
    /// 把已闭合历史收缩到 <paramref name="targetBytes"/>（T10 内存压力 Critical 档）。
    /// </summary>
    public int TrimTo(int targetBytes)
    {
        if (targetBytes is < MinCapacityBytes or > MaxCapacityBytes)
            throw new ArgumentOutOfRangeException(nameof(targetBytes), targetBytes,
                $"收缩目标必须在 {MinCapacityBytes} 到 {MaxCapacityBytes} 字节之间。");
        lock (gate)
        {
            int removed = 0;
            while (bytes > targetBytes && segments.Count > 0)
            {
                int length = segments.Peek().Length;
                segments.Dequeue();
                if (length <= 0) continue;
                bytes -= length;
                removed += length;
                trimmed += length;
            }
            return removed;
        }
    }
    public int Bytes { get { lock (gate) return bytes + partial.Length; } }
    public int SegmentCount { get { lock (gate) return segments.Count; } }
    public long TrimmedBytes { get { lock (gate) return trimmed; } }
    public bool TruncatedHead => TrimmedBytes > 0;
    public bool InAlternateScreen { get { lock (gate) return tracker.InAlternateScreen; } }
    public string RestoreModes { get { lock (gate) return tracker.RestoreModes(); } }

    /// <summary>T6 的快捷键栏需要实时同步 DECCKM（vim/less 的 <c>?1h/?1l</c>）。</summary>
    public bool ApplicationCursorKeys { get { lock (gate) return tracker.ApplicationCursorKeys; } }

    /// <summary>新会话开始（重连/换主机）：历史和扫描状态一起清零。</summary>
    public void Clear()
    {
        lock (gate)
        {
            segments.Clear();
            partial = Array.Empty<byte>();
            bytes = 0;
            trimmed = 0;
            tracker.Reset();
        }
    }

    /// <summary>追加一块 UTF-8（已由 <see cref="Utf8Framer"/> 保证块内码点完整）。</summary>
    public void Append(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty) return;
        lock (gate)
        {
            tracker.Feed(chunk, cuts);
            int start = 0;
            foreach (AnsiCut cut in cuts)
            {
                if (cut.Offset <= start || cut.Offset > chunk.Length) continue;
                Commit(chunk[start..cut.Offset], cut.InAlternateBefore);
                start = cut.Offset;
            }
            if (start < chunk.Length) Stash(chunk[start..]);
        }
    }

    /// <summary>
    /// 生成回放快照。prefix 负责"归位"（复位属性/显示光标/重置滚动区/恢复关键模式/
    /// 必要时进入 alternate screen），suffix 负责"收尾"（复位属性，避免回放的最后一条 SGR 泄漏到新输出）。
    /// </summary>
    public TerminalReplay Snapshot()
    {
        lock (gate)
        {
            var blocks = new List<byte[]>(segments.Count + 2)
            {
                BuildPrefix(tracker.InAlternateScreen, tracker.RestoreModes())
            };
            foreach (byte[] segment in segments)
            {
                // 每段独立 framer：段起点是 Ground 边界，carry 应为 0；独立实例可防止
                // 上一段的异常尾部污染下一段的切块（防御性，代价是每段一次小分配）。
                var segmentFramer = new Utf8Framer(ReplayChunkBytes);
                foreach (byte[] block in segmentFramer.Split(segment)) blocks.Add(block);
            }
            // 块尾尚未遇到 Ground 切点的可见文本也必须回放，否则静默会话的最后一行会丢。
            // 仅当扫描器当前处于 Ground 时才纳入：否则会把半个 CSI/OSC 喂给 xterm，
            // 使回放的第一字节被当成序列参数吞掉。
            int partialBytes = 0;
            if (partial.Length > 0 && tracker.IsGround)
            {
                var partialFramer = new Utf8Framer(ReplayChunkBytes);
                foreach (byte[] block in partialFramer.Split(partial)) blocks.Add(block);
                partialBytes = partial.Length;
            }
            blocks.Add(Suffix);
            return new TerminalReplay(blocks, bytes + partialBytes, trimmed > 0, tracker.InAlternateScreen);
        }
    }

    private void Commit(ReadOnlySpan<byte> span, bool inAlternate)
    {
        if (span.IsEmpty) return;
        byte[] segment = Concat(partial, span);
        partial = Array.Empty<byte>();
        if (inAlternate) return;               // 全屏应用自己会重绘，历史不复述。

        segments.Enqueue(segment);
        bytes += segment.Length;
        while (bytes > capacity && segments.Count > 1)
        {
            byte[] old = segments.Dequeue();
            bytes -= old.Length;
            trimmed += old.Length;
        }
    }

    private void Stash(ReadOnlySpan<byte> span)
    {
        byte[] combined = Concat(partial, span);
        // 防御：恶意/异常流可能长时间不回到 Ground（例如永不结束的 OSC）。
        // 达到容量一半时强制封存，避免 partial 无界增长（段内容可能以残片结尾，回放时由 suffix 兜底）。
        if (combined.Length >= capacity / 2)
        {
            partial = Array.Empty<byte>();
            Commit(combined, tracker.InAlternateScreen);
            return;
        }
        partial = combined;
    }

    private static byte[] BuildPrefix(bool alternate, string modes)
    {
        string text = "\u001b[0m\u001b[?25h\u001b[?7h\u001b[r" + modes + (alternate ? "\u001b[?1049h" : "");
        return Encoding.UTF8.GetBytes(text);
    }

    private static byte[] Concat(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        if (head.IsEmpty) return tail.ToArray();
        if (tail.IsEmpty) return head.ToArray();
        var result = new byte[head.Length + tail.Length];
        head.CopyTo(result);
        tail.CopyTo(result.AsSpan(head.Length));
        return result;
    }
}
