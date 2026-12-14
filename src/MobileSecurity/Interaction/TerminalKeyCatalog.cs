// src/MobileSecurity/Interaction/TerminalKeyCatalog.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>快捷键栏按钮的稳定标识。**不要**用显示文本做标识（本地化会变）。</summary>
public enum TerminalKeyId
{
    Escape = 0, Tab, BackTab, Ctrl, Alt,
    ArrowUp, ArrowDown, ArrowLeft, ArrowRight,
    Home, End, PageUp, PageDown, Insert, Delete, Backspace, Enter,
    Space, Letter,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    Slash, Dash, Pipe, Tilde, Backslash, Dollar, Question, Ampersand, Semicolon,
    Quote, Star, Equals, Plus, Underscore, Hash, At, Percent, Caret, Colon, Comma, Dot, Bang,
}

/// <summary>
/// 一个按钮。`Label` 是显示文本（`Esc`/`Tab`/`←`/`F1`/`/` 这类跨语言通用的缩写与符号不翻译；
/// 中文文案如"空格"由本地化层在 XAML 里覆盖，见 §1.7）。
/// `Letter` 非 `'\0'` 时表示"字母按钮"（A–Z）：无修饰时发字面字符、Ctrl 时发控制字符、Alt 时加 ESC 前缀。
/// </summary>
public sealed record TerminalKeyButton(
    string Id,
    TerminalKeyId Key,
    string Label,
    bool IsModifier = false,
    bool Repeatable = false,
    char Letter = '\0');

public static class TerminalKeyCatalog
{
    /// <summary>顶部固定行：Esc / Tab / Shift+Tab / Ctrl / Alt / 方向键 / Home / End / PgUp / PgDn。</summary>
    public static IReadOnlyList<TerminalKeyButton> Primary { get; } = new TerminalKeyButton[]
    {
        new("escape", TerminalKeyId.Escape, "Esc"),
        new("tab", TerminalKeyId.Tab, "Tab", Repeatable: true),
        new("backtab", TerminalKeyId.BackTab, "⇧Tab", Repeatable: true),
        new("ctrl", TerminalKeyId.Ctrl, "Ctrl", IsModifier: true),
        new("alt", TerminalKeyId.Alt, "Alt", IsModifier: true),
        new("left", TerminalKeyId.ArrowLeft, "←", Repeatable: true),
        new("down", TerminalKeyId.ArrowDown, "↓", Repeatable: true),
        new("up", TerminalKeyId.ArrowUp, "↑", Repeatable: true),
        new("right", TerminalKeyId.ArrowRight, "→", Repeatable: true),
        new("home", TerminalKeyId.Home, "Home"),
        new("end", TerminalKeyId.End, "End"),
        new("pgup", TerminalKeyId.PageUp, "PgUp", Repeatable: true),
        new("pgdn", TerminalKeyId.PageDown, "PgDn", Repeatable: true),
        new("delete", TerminalKeyId.Delete, "Del", Repeatable: true),
        new("backspace", TerminalKeyId.Backspace, "⌫", Repeatable: true),
        new("enter", TerminalKeyId.Enter, "⏎", Repeatable: true),
    };

    /// <summary>F1–F12（第二行，横向滚动）。</summary>
    public static IReadOnlyList<TerminalKeyButton> FunctionRow { get; } = BuildFunctions();

    /// <summary>A–Z（Ctrl/Alt 激活时的主力输入方式：软键盘的字母不会经过粘滞键，见 §1.4 的说明）。</summary>
    public static IReadOnlyList<TerminalKeyButton> LetterRow { get; } = BuildLetters();

    /// <summary>任务书要求的常用符号（`/` `-` `|` `~` 等）。</summary>
    public static IReadOnlyList<TerminalKeyButton> SymbolRow { get; } = new TerminalKeyButton[]
    {
        new("slash", TerminalKeyId.Slash, "/"),
        new("dash", TerminalKeyId.Dash, "-"),
        new("pipe", TerminalKeyId.Pipe, "|"),
        new("tilde", TerminalKeyId.Tilde, "~"),
        new("backslash", TerminalKeyId.Backslash, "\\"),
        new("dollar", TerminalKeyId.Dollar, "$"),
        new("question", TerminalKeyId.Question, "?"),
        new("ampersand", TerminalKeyId.Ampersand, "&"),
        new("semicolon", TerminalKeyId.Semicolon, ";"),
        new("quote", TerminalKeyId.Quote, "'"),
        new("star", TerminalKeyId.Star, "*"),
        new("equals", TerminalKeyId.Equals, "="),
        new("plus", TerminalKeyId.Plus, "+"),
        new("underscore", TerminalKeyId.Underscore, "_"),
        new("hash", TerminalKeyId.Hash, "#"),
        new("at", TerminalKeyId.At, "@"),
        new("percent", TerminalKeyId.Percent, "%"),
        new("caret", TerminalKeyId.Caret, "^"),
        new("colon", TerminalKeyId.Colon, ":"),
        new("comma", TerminalKeyId.Comma, ","),
        new("dot", TerminalKeyId.Dot, "."),
        new("bang", TerminalKeyId.Bang, "!"),
        new("space", TerminalKeyId.Space, "空格"),
    };

    /// <summary>把全部按钮摊平（测试与无障碍遍历用）。</summary>
    public static IEnumerable<TerminalKeyButton> All =>
        Primary.Concat(FunctionRow).Concat(LetterRow).Concat(SymbolRow);

    /// <summary>按稳定 Id 查按钮（XAML 绑定/测试用）。找不到返回 null。</summary>
    public static TerminalKeyButton? Find(string id) =>
        All.FirstOrDefault(button => string.Equals(button.Id, id, StringComparison.Ordinal));

    private static TerminalKeyButton[] BuildFunctions()
    {
        var buttons = new TerminalKeyButton[12];
        for (int number = 1; number <= 12; number++)
            buttons[number - 1] = new TerminalKeyButton(
                "f" + number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TerminalKeyId.F1 + (number - 1), "F" + number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return buttons;
    }

    private static TerminalKeyButton[] BuildLetters()
    {
        var buttons = new TerminalKeyButton[26];
        for (int index = 0; index < 26; index++)
        {
            char letter = (char)('a' + index);
            buttons[index] = new TerminalKeyButton(
                "letter-" + letter, TerminalKeyId.Letter, char.ToUpperInvariant(letter).ToString(), Letter: letter);
        }
        return buttons;
    }
}
