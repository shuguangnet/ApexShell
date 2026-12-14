// tests/MobileTerminal/HistoryChecks.cs（新增）
using System.Text;
using ApexShell.Mobile.Security;

internal static class HistoryChecks
{
    internal static void Run()
    {
        TrimsAtCapacity();
        SkipsAlternateScreen();
        RestoresModes();
        EmptySnapshotStillResets();
        ReplayBlocksRespectChunkSize();
        KeepsUnterminatedTail();
        Harness.Pass("History: bounded trim, alt-screen skip, mode restore, replay chunk size");
    }

    private static void TrimsAtCapacity()
    {
        var history = new TerminalHistoryBuffer(TerminalHistoryBuffer.MinCapacityBytes);   // 32KB
        string block = new string('x', 24 * 1024) + "\n";
        for (int index = 0; index < 10; index++) history.Append(Encoding.UTF8.GetBytes(index + block));
        Harness.Check(history.Bytes <= TerminalHistoryBuffer.MinCapacityBytes,
            $"历史必须 <= 32KB（实际 {history.Bytes}）");
        Harness.Check(history.SegmentCount >= 1, "至少保留一段");
        Harness.Check(history.TruncatedHead, "必须标记头部已截断");
        TerminalReplay replay = history.Snapshot();
        Harness.Check(replay.Blocks.Count >= 2, "快照至少是 prefix + suffix");
        Harness.Equal("9", replay.Blocks[1].Length > 0 ? Encoding.UTF8.GetString(replay.Blocks[1])[..1] : "", "最后一段必须以最新内容开头");
    }

    private static void SkipsAlternateScreen()
    {
        var history = new TerminalHistoryBuffer();
        history.Append(Encoding.UTF8.GetBytes("before\u001b[?1049hVIM-UI-ONLY\u001b[?1049lafter"));
        Harness.Check(!history.InAlternateScreen, "退出 alt screen 后状态必须为 Normal");
        TerminalReplay replay = history.Snapshot();
        string text = Harness.Text(replay.Blocks);
        Harness.Check(text.Contains("before"), "alt screen 之前的内容必须保留");
        Harness.Check(!text.Contains("VIM-UI-ONLY"), "alt screen 期间的内容不得进历史");
        Harness.Check(text.Contains("after"), "alt screen 之后的内容必须保留");
        Harness.Check(!replay.RestoreAlternateScreen, "当前不在 alt screen，快照不得补 1049h");
    }

    private static void RestoresModes()
    {
        var history = new TerminalHistoryBuffer();
        history.Append(Encoding.UTF8.GetBytes("x\u001b[?1h\u001b[?2004h\u001b[?1000h\u001b[?1006h"));
        TerminalReplay replay = history.Snapshot();
        string prefix = Encoding.UTF8.GetString(replay.Blocks[0]);
        Harness.Check(prefix.Contains("\u001b[?1h"), "必须恢复应用光标键模式");
        Harness.Check(prefix.Contains("\u001b[?2004h"), "必须恢复 bracketed paste");
        Harness.Check(prefix.Contains("\u001b[?1000h"), "必须恢复鼠标上报模式");
        Harness.Check(prefix.Contains("\u001b[?1006h"), "必须恢复 SGR 鼠标编码");
        TerminalViewTrackerAfter(history);
    }

    private static void TerminalViewTrackerAfter(TerminalHistoryBuffer history)
    {
        // 进入 alt screen 且未退出：快照必须补 1049h（§2.7.1）。
        history.Append(Encoding.UTF8.GetBytes("\u001b[?1049h"));
        TerminalReplay replay = history.Snapshot();
        Harness.Check(replay.RestoreAlternateScreen, "仍处于 alt screen 时必须标记");
        Harness.Check(Encoding.UTF8.GetString(replay.Blocks[0]).Contains("\u001b[?1049h"),
            "prefix 必须包含 1049h，否则 vim 会画到 normal screen");
    }

    private static void EmptySnapshotStillResets()
    {
        var history = new TerminalHistoryBuffer();
        TerminalReplay replay = history.Snapshot();
        Harness.Equal(2, replay.Blocks.Count, "空历史 = prefix + suffix");
        Harness.Check(Encoding.UTF8.GetString(replay.Blocks[0]).Contains("\u001b[0m"), "prefix 必须复位 SGR");
        Harness.Equal("\u001b[0m", Encoding.UTF8.GetString(replay.Blocks[1]), "suffix 必须是 SGR 复位");
        Harness.Equal(0, replay.Bytes, "空历史字节数为 0");
    }

    private static void ReplayBlocksRespectChunkSize()
    {
        var history = new TerminalHistoryBuffer();
        history.Append(Encoding.UTF8.GetBytes(new string('y', 100 * 1024)));
        TerminalReplay replay = history.Snapshot();
        foreach (byte[] block in replay.Blocks)
            Harness.Check(block.Length <= TerminalHistoryBuffer.ReplayChunkBytes,
                $"回放块不得超过 24KB（实际 {block.Length}）");
        Harness.Equal(100 * 1024, replay.Blocks.Skip(1).Take(replay.Blocks.Count - 2).Sum(block => block.Length),
            "历史字节必须全部进入回放（不含 prefix/suffix）");
    }

    private static void KeepsUnterminatedTail()
    {
        var history = new TerminalHistoryBuffer();
        history.Append(Encoding.UTF8.GetBytes("tail-without-cut"));
        TerminalReplay replay = history.Snapshot();
        Harness.Check(Harness.Text(replay.Blocks).Contains("tail-without-cut"),
            "块尾的 Ground 文本必须可回放（否则静默会话的最后一行会丢）");
        string historyText = Harness.Text(replay.Blocks.Skip(1).Take(replay.Blocks.Count - 2));
        Harness.Check(!historyText.Contains("\u001b["),
            "未闭合的转义序列不得进入回放（partial 只在 Ground 时纳入）");
    }
}
