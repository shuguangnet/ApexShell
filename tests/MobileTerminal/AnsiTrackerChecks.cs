// tests/MobileTerminal/AnsiTrackerChecks.cs（新增）
using System.Text;
using ApexShell.Mobile.Security;

internal static class AnsiTrackerChecks
{
    internal static void Run()
    {
        DetectsAlternateScreenVariants();
        IgnoresOscContent();
        HandlesCrossChunkSequence();
        TracksModes();
        ProducesGroundCuts();
        Harness.Pass("AnsiTracker: 47/1047/1049, OSC isolation, cross-chunk, DECCKM/paste/mouse/autowrap, cuts");
    }

    private static void Feed(AnsiScreenTracker tracker, string text) =>
        tracker.Feed(Encoding.UTF8.GetBytes(text));

    private static void DetectsAlternateScreenVariants()
    {
        foreach (string enter in new[] { "\u001b[?47h", "\u001b[?1047h", "\u001b[?1049h" })
        {
            var tracker = new AnsiScreenTracker();
            Feed(tracker, enter);
            Harness.Check(tracker.InAlternateScreen, enter + " 必须进入 alt screen");
            string exit = enter[..^1] + "l";
            Feed(tracker, exit);
            Harness.Check(!tracker.InAlternateScreen, exit + " 必须退出 alt screen");
        }

        var notAlt = new AnsiScreenTracker();
        Feed(notAlt, "\u001b[?1048h\u001b[?1048l");
        Harness.Check(!notAlt.InAlternateScreen, "1048 只存光标，不得当作 alt screen");
    }

    private static void IgnoresOscContent()
    {
        var tracker = new AnsiScreenTracker();
        Feed(tracker, "\u001b]0;title ?1049h\u0007");
        Harness.Check(!tracker.InAlternateScreen, "OSC 里的 ?1049h 文本不得被误判");
        Harness.Check(tracker.IsGround, "OSC 结束后必须回到 Ground");

        var st = new AnsiScreenTracker();
        Feed(st, "\u001b]2;x\u001b\\");
        Harness.Check(st.IsGround, "OSC 以 ST（ESC \\）结束时也必须回到 Ground");

        var dcs = new AnsiScreenTracker();
        Feed(dcs, "\u001bP1;2?1049h\u001b\\");
        Harness.Check(!dcs.InAlternateScreen, "DCS 内容不得被误判");
    }

    private static void HandlesCrossChunkSequence()
    {
        var tracker = new AnsiScreenTracker();
        string sequence = "\u001b[?1049h";
        byte[] bytes = Encoding.UTF8.GetBytes(sequence);
        for (int index = 0; index < bytes.Length; index++) tracker.Feed(bytes.AsSpan(index, 1));
        Harness.Check(tracker.InAlternateScreen, "逐字节喂入也必须识别 1049h（ESC 与 [ 可跨块）");
    }

    private static void TracksModes()
    {
        var tracker = new AnsiScreenTracker();
        Feed(tracker, "\u001b[?1h");
        Harness.Check(tracker.ApplicationCursorKeys, "?1h 必须开启应用光标键");
        Feed(tracker, "\u001b[?1l");
        Harness.Check(!tracker.ApplicationCursorKeys, "?1l 必须关闭");

        Feed(tracker, "\u001b[?2004h");
        Harness.Check(tracker.BracketedPaste, "?2004h 必须开启 bracketed paste");
        Feed(tracker, "\u001b[?2004l");
        Harness.Check(!tracker.BracketedPaste, "?2004l 必须关闭");

        Feed(tracker, "\u001b[?1000h\u001b[?1006h");
        Harness.Check(tracker.MouseTracking && tracker.MouseMode == 1000 && tracker.MouseSgr,
            "1000h + 1006h 必须记录鼠标模式");
        Feed(tracker, "\u001b[?1002h");
        Harness.Equal(1002, tracker.MouseMode, "1002h 必须切换模式");
        Feed(tracker, "\u001b[?1002l");
        Harness.Check(!tracker.MouseTracking, "1002l 必须关闭");

        Feed(tracker, "\u001b[?7l");
        Harness.Check(!tracker.AutoWrap, "?7l 必须关闭自动换行");
        Feed(tracker, "\u001b[?7h");
        Harness.Check(tracker.AutoWrap, "?7h 必须开启");
    }

    private static void ProducesGroundCuts()
    {
        var tracker = new AnsiScreenTracker();
        var cuts = new List<AnsiCut>();
        tracker.Feed(Encoding.UTF8.GetBytes("abc"), cuts);
        Harness.Equal(0, cuts.Count, "纯文本不产生切点（段可以跨块累积）");

        cuts.Clear();
        string text = "a\u001b[0mb";
        tracker.Feed(Encoding.UTF8.GetBytes(text), cuts);
        Harness.Equal(1, cuts.Count, "一个完整 CSI 产生一个切点");
        Harness.Equal(5, cuts[0].Offset, "切点在 'm' 之后（a=1 + ESC[0m=4）");
        Harness.Check(tracker.IsGround, "切点之后必须是 Ground");
    }
}
