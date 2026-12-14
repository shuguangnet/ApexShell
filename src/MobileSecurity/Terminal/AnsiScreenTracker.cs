// src/MobileSecurity/Terminal/AnsiScreenTracker.cs（新增）
using System.Text;

namespace ApexShell.Mobile.Security;

/// <summary>一个"扫描器回到 Ground"的切点。<c>Offset</c> 是切点后第一个字节的下标。</summary>
public readonly record struct AnsiCut(int Offset, bool InAlternateBefore);

/// <summary>
/// 增量 ANSI 扫描器。**不解析渲染**（那是 xterm 的职责），只回答四个问题：
/// <list type="number">
/// <item>当前是否在 Alternate Screen（<c>?47h/?1047h/?1049h</c>）——决定历史要不要记录；</item>
/// <item>当前是否处于控制序列中间（Ground）——决定历史段能否作为回放起点；</item>
/// <item>应用光标键模式（<c>?1h</c>）、bracketed paste（<c>?2004h</c>）、自动换行（<c>?7h</c>）、
///       鼠标上报（<c>?1000/1002/1003/1006h</c>）的当前值——决定 T6 工具栏该发 CSI 还是 SS3，
///       以及重建后要重放哪些模式；</item>
/// <item>OSC/DCS/APC/PM/SOS 的边界——避免把 OSC 标题里的字符串 <c>?1049h</c> 误判为真实序列。</item>
/// </list>
/// 状态跨调用保持：<c>ESC</c> 落在块尾、<c>[?1049h</c> 落在下一块也能正确识别（测试 §4.5）。
/// </summary>
public sealed class AnsiScreenTracker
{
    private enum State { Ground, Escape, Csi, Osc, OscEscape, ControlString, ControlStringEscape }

    private const int MaxParameters = 32;
    private const int MaxOscBytes = 64 * 1024;

    private readonly byte[] parameters = new byte[MaxParameters];
    private State state;
    private int parameterCount;
    private int oscBytes;
    private bool segmentAlternate;

    public bool InAlternateScreen { get; private set; }
    public bool IsGround => state == State.Ground;
    public bool ApplicationCursorKeys { get; private set; }
    public bool BracketedPaste { get; private set; }
    public bool AutoWrap { get; private set; } = true;
    public bool MouseTracking { get; private set; }
    public int MouseMode { get; private set; }
    public bool MouseSgr { get; private set; }

    /// <summary>扫描一段字节，可选地输出"回到 Ground"的切点（升序，同一位置只出现一次）。</summary>
    public void Feed(ReadOnlySpan<byte> bytes, List<AnsiCut>? cuts = null)
    {
        cuts?.Clear();
        for (int i = 0; i < bytes.Length; i++)
        {
            byte value = bytes[i];
            if (state == State.Ground)
            {
                if (value == 0x1B)
                {
                    segmentAlternate = InAlternateScreen;
                    state = State.Escape;
                }
                else if (value is 0x18 or 0x1A) ResetSequence(i + 1, cuts);
                continue;
            }

            switch (state)
            {
                case State.Escape:
                    if (value == (byte)'[') { state = State.Csi; parameterCount = 0; }
                    else if (value == (byte)']') { state = State.Osc; oscBytes = 0; }
                    else if (value is (byte)'P' or (byte)'X' or (byte)'^' or (byte)'_') state = State.ControlString;
                    else if (value != 0x1B) state = State.Ground;   // 两字节转义（如 ESC c）。
                    break;

                case State.Csi:
                    if (value is >= 0x40 and <= 0x7E)
                    {
                        ApplyCsi(value);
                        state = State.Ground;
                        cuts?.Add(new AnsiCut(i + 1, segmentAlternate));
                    }
                    else if (value is >= 0x20 and <= 0x3F && parameterCount >= 0)
                    {
                        if (parameterCount < parameters.Length) parameters[parameterCount++] = value;
                        else parameterCount = -1;                    // 参数超长：忽略该序列（仍正确回 Ground）。
                    }
                    else if (value is 0x18 or 0x1A) ResetSequence(i + 1, cuts);
                    break;

                case State.Osc:
                    if (value == 0x07) { state = State.Ground; cuts?.Add(new AnsiCut(i + 1, segmentAlternate)); }
                    else if (value == 0x1B) state = State.OscEscape;
                    else if (value is 0x18 or 0x1A) ResetSequence(i + 1, cuts);
                    else if (++oscBytes > MaxOscBytes) { state = State.Ground; cuts?.Add(new AnsiCut(i + 1, segmentAlternate)); }
                    break;

                case State.OscEscape:
                    if (value == (byte)'\\') { state = State.Ground; cuts?.Add(new AnsiCut(i + 1, segmentAlternate)); }
                    else state = State.Osc;
                    break;

                case State.ControlString:
                    if (value == 0x1B) state = State.ControlStringEscape;
                    else if (value is 0x18 or 0x1A) ResetSequence(i + 1, cuts);
                    break;

                case State.ControlStringEscape:
                    if (value == (byte)'\\') { state = State.Ground; cuts?.Add(new AnsiCut(i + 1, segmentAlternate)); }
                    else state = State.ControlString;
                    break;
            }
        }
    }

    /// <summary>重建后需要重放的模式序列（幂等；只包含会改变输入/显示语义的模式）。</summary>
    public string RestoreModes()
    {
        var builder = new StringBuilder(64);
        builder.Append(ApplicationCursorKeys ? "\u001b[?1h" : "\u001b[?1l");
        builder.Append(AutoWrap ? "\u001b[?7h" : "\u001b[?7l");
        builder.Append(BracketedPaste ? "\u001b[?2004h" : "\u001b[?2004l");
        if (MouseTracking) builder.Append("\u001b[?").Append(MouseMode).Append('h');
        builder.Append(MouseSgr ? "\u001b[?1006h" : "\u001b[?1006l");
        return builder.ToString();
    }

    /// <summary>新会话开始：所有状态回到初始值（auto-wrap 默认开启，与 DEC 默认一致）。</summary>
    public void Reset()
    {
        state = State.Ground;
        parameterCount = 0;
        oscBytes = 0;
        segmentAlternate = false;
        InAlternateScreen = false;
        ApplicationCursorKeys = false;
        BracketedPaste = false;
        AutoWrap = true;
        MouseTracking = false;
        MouseMode = 0;
        MouseSgr = false;
    }

    private void ResetSequence(int offset, List<AnsiCut>? cuts)
    {
        state = State.Ground;
        parameterCount = 0;
        cuts?.Add(new AnsiCut(offset, segmentAlternate));
    }

    private void ApplyCsi(byte final)
    {
        bool set;
        if (final == (byte)'h') set = true;
        else if (final == (byte)'l') set = false;
        else return;
        if (parameterCount <= 0 || parameters[0] != (byte)'?') return;

        int value = 0;
        bool seen = false;
        for (int index = 1; index <= parameterCount; index++)
        {
            byte token = index < parameterCount ? parameters[index] : (byte)';';
            if (token is >= (byte)'0' and <= (byte)'9')
            {
                value = value * 10 + (token - '0');
                if (value > 1_000_000) value = 1_000_000;
                seen = true;
            }
            else if (token == (byte)';')
            {
                if (seen) ApplyMode(value, set);
                value = 0;
                seen = false;
            }
            else
            {
                value = 0;
                seen = false;
            }
        }
    }

    private void ApplyMode(int mode, bool set)
    {
        switch (mode)
        {
            case 1: ApplicationCursorKeys = set; break;
            case 7: AutoWrap = set; break;
            case 47:
            case 1047:
            case 1049:
                InAlternateScreen = set;
                break;
            case 1000:
            case 1002:
            case 1003:
                if (set) { MouseTracking = true; MouseMode = mode; }
                else if (MouseMode == mode) { MouseTracking = false; MouseMode = 0; }
                break;
            case 1006: MouseSgr = set; break;
            case 2004: BracketedPaste = set; break;
        }
    }
}
