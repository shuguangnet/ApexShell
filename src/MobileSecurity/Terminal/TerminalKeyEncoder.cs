// src/MobileSecurity/Terminal/TerminalKeyEncoder.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 生成 T6 工具栏需要的键序列。所有值都是 xterm 6.0.0 的默认输出（与物理键盘逐字节一致），
/// 应用光标键模式（DECCKM，<c>?1h</c>）下方向键/Home/End 用 SS3，其余用 CSI。
/// <para>
/// **不是 UI**：本类只有字符串常量与一个模式开关；按钮、长按、震动反馈属于 T6。
/// </para>
/// </summary>
public sealed class TerminalKeyEncoder
{
    /// <summary>由 <see cref="AnsiScreenTracker.ApplicationCursorKeys"/> 同步（vim/less 会打开它）。</summary>
    public bool ApplicationCursorKeys { get; set; }

    public string ArrowUp => ApplicationCursorKeys ? "\u001bOA" : "\u001b[A";
    public string ArrowDown => ApplicationCursorKeys ? "\u001bOB" : "\u001b[B";
    public string ArrowRight => ApplicationCursorKeys ? "\u001bOC" : "\u001b[C";
    public string ArrowLeft => ApplicationCursorKeys ? "\u001bOD" : "\u001b[D";
    public string Home => ApplicationCursorKeys ? "\u001bOH" : "\u001b[H";
    public string End => ApplicationCursorKeys ? "\u001bOF" : "\u001b[F";

    public string Insert => "\u001b[2~";
    public string Delete => "\u001b[3~";
    public string PageUp => "\u001b[5~";
    public string PageDown => "\u001b[6~";
    public string BackTab => "\u001b[Z";
    public string Tab => "\t";
    public string Enter => "\r";
    public string Escape => "\u001b";
    public string Backspace => "\u007f";

    /// <summary>F1–F12。F1–F4 是 SS3（xterm 默认），F5–F12 是 CSI。</summary>
    public string Function(int number) => number switch
    {
        1 => "\u001bOP",
        2 => "\u001bOQ",
        3 => "\u001bOR",
        4 => "\u001bOS",
        5 => "\u001b[15~",
        6 => "\u001b[17~",
        7 => "\u001b[18~",
        8 => "\u001b[19~",
        9 => "\u001b[20~",
        10 => "\u001b[21~",
        11 => "\u001b[23~",
        12 => "\u001b[24~",
        _ => throw new ArgumentOutOfRangeException(nameof(number), number, "只支持 F1–F12。"),
    };

    /// <summary>Ctrl+A..Ctrl+Z（0x01..0x1A）。</summary>
    public string Control(char letter)
    {
        char upper = char.ToUpperInvariant(letter);
        if (upper is < 'A' or > 'Z')
            throw new ArgumentOutOfRangeException(nameof(letter), letter, "只支持 A–Z。");
        return ((char)(upper - 64)).ToString();
    }

    /// <summary>Alt+字符：ESC 前缀。</summary>
    public string Alt(char letter) => "\u001b" + letter;
}
