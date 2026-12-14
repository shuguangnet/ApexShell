using System.Text.Json;
using ApexShell.Mobile.Security;
using Microsoft.Maui.Storage;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 命令历史与快捷命令库（T11 裁定 C-05）。
/// 基于 MAUI <see cref="Preferences.Default"/> 本地存储，上限 500 条去重，不联网、不落独立明文配置库。
/// </summary>
internal sealed class MauiCommandLibrary : ITerminalCommandLibrary
{
    private const string HistoryKey = "ApexShell.Terminal.CommandHistory.v1";
    private const string SnippetsKey = "ApexShell.Terminal.CommandSnippets.v1";
    private const int MaxHistory = 500;
    private readonly object gate = new();

    public IReadOnlyList<string> History()
    {
        lock (gate) return ReadList(HistoryKey);
    }

    public IReadOnlyList<TerminalSnippet> Snippets()
    {
        lock (gate)
        {
            string raw = Preferences.Default.Get(SnippetsKey, string.Empty);
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<TerminalSnippet>();
            try
            {
                return JsonSerializer.Deserialize<List<TerminalSnippet>>(raw) ?? [];
            }
            catch (JsonException)
            {
                return Array.Empty<TerminalSnippet>();
            }
        }
    }

    public void Remember(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        string trimmed = command.Trim();
        lock (gate)
        {
            var list = ReadList(HistoryKey).ToList();
            list.RemoveAll(item => string.Equals(item, trimmed, StringComparison.Ordinal));
            list.Insert(0, trimmed);
            if (list.Count > MaxHistory) list.RemoveRange(MaxHistory, list.Count - MaxHistory);
            Preferences.Default.Set(HistoryKey, JsonSerializer.Serialize(list));
        }
    }

    private static IReadOnlyList<string> ReadList(string key)
    {
        string raw = Preferences.Default.Get(key, string.Empty);
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(raw) ?? [];
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
