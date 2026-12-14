// src/MobileSecurity/Interaction/TerminalClipboardPolicy.cs（新增）
using System.Text;

namespace ApexShell.Mobile.Security;

/// <summary>剪贴板文本的边界策略（纯函数）。</summary>
public static class TerminalClipboardPolicy
{
    /// <summary>粘贴上限：与 <c>terminal.js:127</c> 的 1048576 同值。</summary>
    public const int MaxPasteCharacters = 1_048_576;

    /// <summary>复制上限：与桌面 <c>SessionPane.xaml.cs:499</c> 的 1000000 同值。</summary>
    public const int MaxCopyCharacters = 1_000_000;

    /// <summary>
    /// 复制前的规范化：把 CRLF 统一成 LF（跨平台剪贴板一致性），不做 Trim（复制必须是精确的），
    /// 超限/空串返回 false。
    /// </summary>
    public static bool TryNormalizeCopy(string? selection, out string value)
    {
        value = "";
        if (string.IsNullOrEmpty(selection)) return false;
        string normalized = selection.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.Length > MaxCopyCharacters) return false;
        value = normalized;
        return true;
    }

    /// <summary>
    /// 粘贴前的净化 + **尾部换行剥离**。
    /// <para>
    /// 与桌面的差异（有意）：桌面 `RunTerminalShortcut("paste")` 原样发剪贴板
    /// （`SessionPane.Tools.cs:238-243`），移动端从"复制一条命令"到"点粘贴"之间只有一次点击，
    /// 保留结尾换行会**立刻执行**那条命令。T6 默认剥离**一层**尾部换行，并通过
    /// <paramref name="strippedTrailingNewline"/> 告知 UI 显示"未发送结尾换行"。
    /// 用户要执行时用草稿弹窗的"粘贴并执行"（§2.4）。
    /// </para>
    /// </summary>
    public static bool TryPreparePaste(string? text, out string value, out bool strippedTrailingNewline)
    {
        value = "";
        strippedTrailingNewline = false;
        if (string.IsNullOrEmpty(text)) return false;

        var builder = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            if (character == '\0') continue;
            if (char.IsControl(character) && character is not ('\r' or '\n' or '\t')) continue;
            builder.Append(character);
        }
        string prepared = builder.ToString();
        if (prepared.Length == 0) return false;

        if (prepared.EndsWith("\r\n", StringComparison.Ordinal))
        {
            prepared = prepared[..^2];
            strippedTrailingNewline = true;
        }
        else if (prepared.EndsWith('\n') || prepared.EndsWith('\r'))
        {
            prepared = prepared[..^1];
            strippedTrailingNewline = true;
        }

        if (prepared.Length == 0) return false;
        if (prepared.Length > MaxPasteCharacters) return false;
        value = prepared;
        return true;
    }
}
