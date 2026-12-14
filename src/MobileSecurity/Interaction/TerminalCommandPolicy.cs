// src/MobileSecurity/Interaction/TerminalCommandPolicy.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 命令面板的"执行"策略。逐条对齐桌面 <c>SessionPane.Tools.cs:255-260</c> 与 `:334-360`：
/// 拒绝含控制字符（除 CR/LF/TAB）的输入、换行统一成 CR、按需追加 CR。
/// </summary>
public static class TerminalCommandPolicy
{
    public const int MaxCommandCharacters = 64 * 1024;

    public static bool TryPrepare(string? command, bool appendReturn, out string outgoing)
    {
        outgoing = "";
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (command.Length > MaxCommandCharacters) return false;
        foreach (char character in command)
            if (char.IsControl(character) && character is not ('\r' or '\n' or '\t')) return false;
        string text = command.ReplaceLineEndings("\r");
        if (appendReturn && !text.EndsWith('\r')) text += "\r";
        outgoing = text;
        return true;
    }
}

/// <summary>把命令面板的结果写进会话（<c>SendTextAsync</c> 由调用方注入，便于测试）。</summary>
public sealed class TerminalCommandDispatcher
{
    private readonly Func<string, CancellationToken, Task> send;

    public TerminalCommandDispatcher(Func<string, CancellationToken, Task> send)
    {
        this.send = send ?? throw new ArgumentNullException(nameof(send));
    }

    public async Task<bool> ExecuteAsync(string? command, bool appendReturn, CancellationToken token)
    {
        if (!TerminalCommandPolicy.TryPrepare(command, appendReturn, out string outgoing)) return false;
        await send(outgoing, token).ConfigureAwait(false);
        return true;
    }
}
