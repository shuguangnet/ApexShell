// src/MobileSecurity/Terminal/Utf8Framer.cs（新增）
using System.Text;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 把任意字节流切成"每块都以完整 UTF-8 码点结尾"的块，块长 &lt;= <see cref="ChunkBytes"/>。
/// <para>
/// 算法：从窗口末尾向前跳过最多 3 个 continuation 字节（<c>10xxxxxx</c>），定位首字节，
/// 按首字节算码点长度；若码点跨过窗口末尾，就把窗口截断在该首字节处，剩余字节进
/// 4 字节的 carry，与下一次输入拼接。**任何块单独做 UTF-8 解码都不会产生 U+FFFD。**
/// </para>
/// <para>
/// 只处理 UTF-8 边界；GB18030/GBK 的流式解码由 Core 的
/// <c>TerminalSession.ReadAsync</c>（<c>SshTransport.cs:300-315</c>）完成，这里**不重复实现**。
/// </para>
/// </summary>
public sealed class Utf8Framer
{
    public const int MaxUtf8Sequence = 4;

    private readonly int chunkBytes;
    private readonly byte[] carry = new byte[MaxUtf8Sequence];
    private int carried;

    public Utf8Framer(int chunkBytes = 24 * 1024)
    {
        if (chunkBytes is < MaxUtf8Sequence or > 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), chunkBytes,
                $"块大小必须在 {MaxUtf8Sequence} 到 1048576 之间。");
        this.chunkBytes = chunkBytes;
    }

    public int ChunkBytes => chunkBytes;

    /// <summary>尚未发出的不完整码点字节数（0..3）。</summary>
    public int CarriedBytes => carried;

    /// <summary>一次性切分（测试与回放用；会清空 carry 状态）。</summary>
    public IReadOnlyList<byte[]> Split(ReadOnlySpan<byte> input)
    {
        var chunks = new List<byte[]>();
        Push(input, chunks);
        return chunks;
    }

    /// <summary>
    /// 流式切分。调用方把上一次 <see cref="Split"/> 未发出的尾部字节视为"已在 framer 里"，
    /// 下一次直接 <c>Push</c> 新字节即可（carry 自动拼接，顺序不变）。
    /// </summary>
    public void Push(ReadOnlySpan<byte> input, List<byte[]> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        if (input.IsEmpty) return;

        // 快路径：没有 carry，且本次输入不超过一块。
        if (carried == 0 && input.Length <= chunkBytes)
        {
            int safe = SafeLength(input);
            if (safe == input.Length)
            {
                chunks.Add(input.ToArray());
                return;
            }
            if (safe == 0)
            {
                // 输入本身从一个码点中间开始（上游破坏）。4 字节以内才保留；
                // 更长说明不是合法 UTF-8，整块交给渲染器做替换字符，避免丢数据。
                if (input.Length > MaxUtf8Sequence) { chunks.Add(input.ToArray()); return; }
                input.CopyTo(carry);
                carried = input.Length;
                return;
            }
            chunks.Add(input[..safe].ToArray());
            input[safe..].CopyTo(carry);
            carried = input.Length - safe;
            return;
        }

        byte[] joined = new byte[carried + input.Length];
        carry.AsSpan(0, carried).CopyTo(joined);
        input.CopyTo(joined.AsSpan(carried));
        carried = 0;

        int offset = 0;
        while (offset < joined.Length)
        {
            int available = joined.Length - offset;
            int take = Math.Min(chunkBytes, available);
            ReadOnlySpan<byte> window = joined.AsSpan(offset, take);
            int safe = SafeLength(window);
            if (safe == 0)
            {
                if (window.Length > MaxUtf8Sequence)
                {
                    chunks.Add(window.ToArray());
                    offset += window.Length;
                    continue;
                }
                window.CopyTo(carry);
                carried = window.Length;
                offset += window.Length;
                break;
            }
            chunks.Add(window[..safe].ToArray());
            offset += safe;
        }
    }

    /// <summary>
    /// 返回窗口内"最后一个完整码点的结束位置"。
    /// 0 表示整个窗口是一个未完成码点的前缀；返回值 == <c>bytes.Length</c> 表示窗口末尾干净。
    /// </summary>
    public static int SafeLength(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return 0;
        int index = bytes.Length - 1;
        int continuation = 0;
        while (index >= 0 && continuation < MaxUtf8Sequence && (bytes[index] & 0xC0) == 0x80)
        {
            index--;
            continuation++;
        }
        if (index < 0) return 0;               // 窗口全程都是 continuation：起点在码点中间。
        int expected = SequenceLength(bytes[index]);
        return index + expected <= bytes.Length ? bytes.Length : index;
    }

    private static int SequenceLength(byte lead) => lead switch
    {
        < 0x80 => 1,
        >= 0xC2 and <= 0xDF => 2,
        >= 0xE0 and <= 0xEF => 3,
        >= 0xF0 and <= 0xF4 => 4,
        _ => 1,                                // 0x80..0xC1、0xF5..0xFF：非法首字节，按单字节前进（防死循环）。
    };
}
