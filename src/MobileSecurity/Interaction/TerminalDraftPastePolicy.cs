// src/MobileSecurity/Interaction/TerminalDraftPastePolicy.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>一份可发送的草稿。</summary>
public sealed record TerminalDraft(string Text, bool AppendReturn, bool StrippedTrailingNewline);

/// <summary>
/// 草稿（多行）发送策略。默认 <c>AppendReturn = false</c>（粘贴不执行），
/// 这是移动端"误回车保护"的核心：草稿弹窗的默认按钮是"粘贴"，"粘贴并执行"是次要按钮。
/// </summary>
public static class TerminalDraftPastePolicy
{
    /// <summary>草稿上限 64K 字符（远大于 1MB 的剪贴板上限，因为草稿是手打的）。</summary>
    public const int MaxDraftCharacters = 64 * 1024;

    /// <summary>草稿最大行数（超过说明用户想传文件，不是命令）。</summary>
    public const int MaxDraftLines = 512;

    public static bool TryBuild(string? text, bool appendReturn, out TerminalDraft draft, out string? error)
    {
        draft = new TerminalDraft("", false, false);
        error = null;
        if (string.IsNullOrEmpty(text))
        {
            error = "草稿为空。";
            return false;
        }
        if (text.Length > MaxDraftCharacters)
        {
            error = $"草稿超过 {MaxDraftCharacters} 字符。";
            return false;
        }
        int lines = 1;
        foreach (char character in text)
            if (character == '\n') lines++;
        if (lines > MaxDraftLines)
        {
            error = $"草稿超过 {MaxDraftLines} 行，请精简后再发送。";
            return false;
        }
        if (!TerminalClipboardPolicy.TryPreparePaste(text, out string prepared, out bool stripped))
        {
            error = "草稿只包含控制字符或超过粘贴上限。";
            return false;
        }
        // 统一成 LF：xterm 的 paste 会按自身规则处理换行；混合 CRLF 会在 bracketed paste 里出现空行。
        draft = new TerminalDraft(prepared.Replace("\r\n", "\n", StringComparison.Ordinal), appendReturn, stripped);
        return true;
    }
}
