// tests/MobileTerminal/PoolChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class PoolChecks
{
    internal static void Run()
    {
        KeepsActiveAndNext();
        CapsAtTwo();
        EvictsHidden();
        SingleTab();
        UnknownActiveEvictsAll();
        Harness.Pass("Pool: keep active+next, cap 2, evict hidden, single tab, unknown active");
    }

    private static void KeepsActiveAndNext()
    {
        var policy = new TerminalViewPoolPolicy(2);
        TerminalPoolDecision decision = policy.Decide(["A", "B", "C", "D"], "B", ["A", "B"]);
        Harness.Sequence(["B", "C"], decision.Keep, "活跃 + 下一个邻居");
        Harness.Sequence(["A"], decision.Evict, "回收 A");
        Harness.Sequence(Array.Empty<string>(), decision.Create, "C 已 live 时无需创建");
    }

    private static void CapsAtTwo()
    {
        var policy = new TerminalViewPoolPolicy(2);
        TerminalPoolDecision decision = policy.Decide(["A", "B", "C"], "A", Array.Empty<string>());
        Harness.Equal(2, decision.Keep.Count, "最多 2 个活跃视图");
        Harness.Sequence(["A", "B"], decision.Keep, "活跃 + 下一个");
        Harness.Sequence(["A", "B"], decision.Create, "两个都要创建");
    }

    private static void EvictsHidden()
    {
        var policy = new TerminalViewPoolPolicy(2);
        TerminalPoolDecision decision = policy.Decide(["A", "B", "C"], "C", ["A", "B", "C"]);
        Harness.Sequence(["C", "B"], decision.Keep, "最后一个标签没有下一个邻居时取前一个");
        Harness.Sequence(["A"], decision.Evict, "A 必须回收");
    }

    private static void SingleTab()
    {
        var policy = new TerminalViewPoolPolicy(2);
        TerminalPoolDecision decision = policy.Decide(["A"], "A", Array.Empty<string>());
        Harness.Sequence(["A"], decision.Keep, "单标签只保留自己");
        Harness.Sequence(["A"], decision.Create, "需要创建");
    }

    private static void UnknownActiveEvictsAll()
    {
        var policy = new TerminalViewPoolPolicy(2);
        TerminalPoolDecision decision = policy.Decide(["A", "B"], "Z", ["A", "B"]);
        Harness.Equal(0, decision.Keep.Count, "活跃标签不存在时不保留任何视图");
        Harness.Equal(2, decision.Evict.Count, "全部回收");
        Harness.Equal(0, decision.Create.Count, "不创建");
    }
}
