// src/MobileSecurity/Interaction/TerminalKeyBindingEngine.cs（新增）
namespace ApexShell.Mobile.Security;

public enum TerminalKeyPressKind
{
    /// <summary>产生了一段要写入 PTY 的序列。</summary>
    Sequence,
    /// <summary>只切换了修饰键状态（不发任何字节）。</summary>
    ModifierToggled,
}

/// <summary>一次按键的纯数据结果（UI 用它更新粘滞指示与提示，不直接碰网络）。</summary>
public sealed record TerminalKeyPress(
    TerminalKeyPressKind Kind,
    string Sequence,
    ModifierCombo Modifiers,
    TerminalModifier? Toggled = null,
    ModifierLockMode Mode = ModifierLockMode.Off,
    bool ModifierIgnored = false)
{
    public bool HasSequence => Kind == TerminalKeyPressKind.Sequence && Sequence.Length > 0;

    public static TerminalKeyPress ForSequence(string sequence, ModifierCombo combo, bool ignored = false) =>
        new(TerminalKeyPressKind.Sequence, sequence, combo, null, ModifierLockMode.Off, ignored);

    public static TerminalKeyPress ForToggle(TerminalModifier modifier, ModifierLockMode mode, ModifierCombo combo) =>
        new(TerminalKeyPressKind.ModifierToggled, "", combo, modifier, mode);
}

/// <summary>
/// 快捷键栏的编码器：把 <see cref="TerminalKeyButton"/> 变成要写进 PTY 的字符串。
/// <para>
/// **合成规则（明确、可测、与 xterm 的默认键序一致）**：
/// <list type="number">
/// <item>字母按钮：无修饰 → 字面小写字符；Ctrl → <c>encoder.Control(letter)</c>（0x01–0x1A）；
///       Alt → <c>encoder.Alt(letter)</c>（ESC 前缀）；Ctrl+Alt → 只取 Ctrl（xterm 对 CSI/控制字符不加 ESC）。</item>
/// <item>功能键/方向键/Home/End/PgUp/PgDn/Tab/BackTab/Enter/Escape/Backspace/Insert/Delete：
///       序列来自 <see cref="TerminalKeyEncoder"/>；Alt 激活时对 Enter/Tab/Backspace/Escape 加 ESC 前缀，
///       对 CSI/SS3 序列**忽略** Alt 并置 <see cref="TerminalKeyPress.ModifierIgnored"/>。</item>
/// <item>符号按钮：无修饰 → 字面字符；Alt → ESC 前缀；Ctrl → 忽略并置位（终端里 Ctrl+符号 的语义因程序而异，不猜）。</item>
/// </list>
/// </para>
/// <para>
/// **软键盘的边界（必须写在实现里）**：软键盘的字母输入走 `terminal.js:123-128` 的 `onData` → 上行 `input`，
/// 不经过本类，因此"粘滞 Ctrl + 软键盘按 C"不会产生 Ctrl+C。T6 的解法是**字母行按钮**
/// （<see cref="TerminalKeyCatalog.LetterRow"/>）：粘滞 Ctrl 激活时把字母行推到第一屏，用户点 `C` 即发 `\u0003`。
/// </para>
/// </summary>
public sealed class TerminalKeyBindingEngine
{
    private readonly TerminalKeyEncoder encoder;
    private readonly Func<bool> readApplicationCursorKeys;
    private readonly ModifierLockState modifiers = new();

    public TerminalKeyBindingEngine(TerminalKeyEncoder encoder, Func<bool>? readApplicationCursorKeys = null)
    {
        this.encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        this.readApplicationCursorKeys = readApplicationCursorKeys ?? static () => false;
    }

    /// <summary>粘滞修饰键状态（UI 直接绑定三态指示，不复制状态）。</summary>
    public ModifierLockState Modifiers => modifiers;

    /// <summary>当前编码器是否处于应用光标键模式（诊断/测试用）。</summary>
    public bool ApplicationCursorKeys => encoder.ApplicationCursorKeys;

    /// <summary>从终端引擎同步 DECCKM。返回是否发生变化（UI 可据此刷新一次提示）。</summary>
    public bool SyncCursorKeys()
    {
        bool application = readApplicationCursorKeys();
        if (encoder.ApplicationCursorKeys == application) return false;
        encoder.ApplicationCursorKeys = application;
        return true;
    }

    /// <summary>点按一个按钮。**必须**在 UI 线程调用（它只做纯计算，不触碰网络）。</summary>
    public TerminalKeyPress Press(TerminalKeyButton button, long now)
    {
        ArgumentNullException.ThrowIfNull(button);
        if (button.IsModifier) return Toggle(button.Key, now);
        // 关键：每次按键前同步 DECCKM，保证 vim/less 打开 ?1h 后立刻切到 SS3。
        SyncCursorKeys();
        // 先快照"发送时"的修饰键组合，再 Consume：否则返回的 Modifiers 会是消费后的空组合，
        // UI 无法显示"这次是按了 Ctrl 发的"。
        ModifierCombo combo = modifiers.Combo;
        string sequence = Encode(button, combo, out bool ignored);
        modifiers.Consume();
        return TerminalKeyPress.ForSequence(sequence, combo, ignored);
    }

    private TerminalKeyPress Toggle(TerminalKeyId key, long now)
    {
        TerminalModifier modifier = key == TerminalKeyId.Alt ? TerminalModifier.Alt : TerminalModifier.Ctrl;
        ModifierLockMode mode = modifiers.Tap(modifier, now);
        return TerminalKeyPress.ForToggle(modifier, mode, modifiers.Combo);
    }

    private string Encode(TerminalKeyButton button, ModifierCombo combo, out bool ignored)
    {
        ignored = false;
        if (button.Letter != '\0')
        {
            if (combo.Ctrl) return encoder.Control(button.Letter);
            if (combo.Alt) return encoder.Alt(button.Letter);
            return button.Letter.ToString();
        }

        string text = Base(button.Key);
        bool altApplies = combo.Alt && IsAltApplicable(button.Key);
        if (combo.Ctrl) ignored = true;              // 非字母按钮不接受 Ctrl
        if (combo.Alt && !altApplies) ignored = true; // CSI/SS3 功能键不接受 Alt
        return altApplies ? "\u001b" + text : text;
    }

    /// <summary>Alt 只对"字符/Enter/Tab/Backspace/Escape/空格/符号"有意义（与 xterm 一致）。</summary>
    private static bool IsAltApplicable(TerminalKeyId key) =>
        key is TerminalKeyId.Enter or TerminalKeyId.Tab or TerminalKeyId.Backspace or TerminalKeyId.Escape
            or TerminalKeyId.Space or TerminalKeyId.Letter
            or >= TerminalKeyId.Slash;

    private string Base(TerminalKeyId key)
    {
        if (key is >= TerminalKeyId.F1 and <= TerminalKeyId.F12)
            return encoder.Function((int)key - (int)TerminalKeyId.F1 + 1);
        return key switch
        {
            TerminalKeyId.Escape => encoder.Escape,
            TerminalKeyId.Tab => encoder.Tab,
            TerminalKeyId.BackTab => encoder.BackTab,
            TerminalKeyId.Enter => encoder.Enter,
            TerminalKeyId.Backspace => encoder.Backspace,
            TerminalKeyId.Insert => encoder.Insert,
            TerminalKeyId.Delete => encoder.Delete,
            TerminalKeyId.PageUp => encoder.PageUp,
            TerminalKeyId.PageDown => encoder.PageDown,
            TerminalKeyId.Home => encoder.Home,
            TerminalKeyId.End => encoder.End,
            TerminalKeyId.ArrowUp => encoder.ArrowUp,
            TerminalKeyId.ArrowDown => encoder.ArrowDown,
            TerminalKeyId.ArrowLeft => encoder.ArrowLeft,
            TerminalKeyId.ArrowRight => encoder.ArrowRight,
            TerminalKeyId.Space => " ",
            TerminalKeyId.Slash => "/",
            TerminalKeyId.Dash => "-",
            TerminalKeyId.Pipe => "|",
            TerminalKeyId.Tilde => "~",
            TerminalKeyId.Backslash => "\\",
            TerminalKeyId.Dollar => "$",
            TerminalKeyId.Question => "?",
            TerminalKeyId.Ampersand => "&",
            TerminalKeyId.Semicolon => ";",
            TerminalKeyId.Quote => "'",
            TerminalKeyId.Star => "*",
            TerminalKeyId.Equals => "=",
            TerminalKeyId.Plus => "+",
            TerminalKeyId.Underscore => "_",
            TerminalKeyId.Hash => "#",
            TerminalKeyId.At => "@",
            TerminalKeyId.Percent => "%",
            TerminalKeyId.Caret => "^",
            TerminalKeyId.Colon => ":",
            TerminalKeyId.Comma => ",",
            TerminalKeyId.Dot => ".",
            TerminalKeyId.Bang => "!",
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "未知的终端按键。"),
        };
    }
}
