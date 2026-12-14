// tests/MobileInteraction/TabChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class TabChecks
{
    internal static void Run()
    {
        OpenActivatesNewest();
        ActivateRejectsUnknown();
        RenameNormalizes();
        ClosePrefersRightNeighbour();
        CloseLastPrefersLeftNeighbour();
        CloseInactiveKeepsActive();
        PlanCloseConfirmsOnlyBusy();
        CapAtMaxTabs();
        DuplicateIdsAreRejected();
        Harness.Pass("Tabs: open / activate / rename / close neighbours / plan / cap / duplicate ids");
    }

    private static TerminalTabController Controller()
    {
        int next = 0;
        return new TerminalTabController(() => "tab-" + (++next));
    }

    private static void OpenActivatesNewest()
    {
        TerminalTabController tabs = Controller();
        TerminalTab first = tabs.Open(Guid.NewGuid(), "alpha");
        TerminalTab second = tabs.Open(Guid.NewGuid(), "beta");
        Harness.Equal(second.Id, tabs.ActiveId, "新标签自动激活");
        Harness.Sequence(new[] { first.Id, second.Id }, tabs.OrderedIds, "顺序是打开顺序");
        Harness.Equal("beta", tabs.Active!.Title, "标题来自 ServerProfile.Name");
    }

    private static void ActivateRejectsUnknown()
    {
        TerminalTabController tabs = Controller();
        TerminalTab tab = tabs.Open(Guid.NewGuid(), "alpha");
        Harness.Check(tabs.Activate(tab.Id), "切到自己返回 true");
        Harness.Check(!tabs.Activate("nope"), "未知 id 返回 false");
    }

    private static void RenameNormalizes()
    {
        TerminalTabController tabs = Controller();
        TerminalTab tab = tabs.Open(Guid.NewGuid(), "alpha");
        Harness.Equal("hello", tabs.Rename(tab.Id, "  he\u0001llo  "), "去控制字符并 Trim");
        Harness.Equal("hello", tab.Title, "Title 已更新");
        Harness.Equal("alpha", tabs.Rename(tab.Id, "   "), "空白回退默认标题");
        string longTitle = new string('x', 200);
        Harness.Equal(64, tabs.Rename(tab.Id, longTitle)!.Length, "标题截断到 64");
        Harness.Equal(null, tabs.Rename("nope", "x"), "未知 id 返回 null");
    }

    private static void ClosePrefersRightNeighbour()
    {
        TerminalTabController tabs = Controller();
        TerminalTab a = tabs.Open(Guid.NewGuid(), "a");
        TerminalTab b = tabs.Open(Guid.NewGuid(), "b");
        TerminalTab c = tabs.Open(Guid.NewGuid(), "c");
        Harness.Check(tabs.Close(b.Id, out string? next), "关闭中间标签");
        Harness.Equal(c.Id, next, "活跃标签关闭后取右邻");
        Harness.Equal(c.Id, tabs.ActiveId, "ActiveId 已迁移");
        Harness.Sequence(new[] { a.Id, c.Id }, tabs.OrderedIds, "顺序保持");
    }

    private static void CloseLastPrefersLeftNeighbour()
    {
        TerminalTabController tabs = Controller();
        TerminalTab a = tabs.Open(Guid.NewGuid(), "a");
        TerminalTab b = tabs.Open(Guid.NewGuid(), "b");
        Harness.Check(tabs.Close(b.Id, out string? next), "关闭最后一个");
        Harness.Equal(a.Id, next, "末位关闭后取左邻");
        Harness.Check(tabs.Close(a.Id, out string? none), "关闭唯一标签");
        Harness.Equal(null, none, "没有下一个活跃标签");
        Harness.Equal(null, tabs.ActiveId, "ActiveId 为 null");
    }

    private static void CloseInactiveKeepsActive()
    {
        TerminalTabController tabs = Controller();
        TerminalTab a = tabs.Open(Guid.NewGuid(), "a");
        TerminalTab b = tabs.Open(Guid.NewGuid(), "b");
        tabs.Activate(b.Id);
        Harness.Check(tabs.Close(a.Id, out string? next), "关闭非活跃标签");
        Harness.Equal(b.Id, next, "活跃指针不变");
    }

    private static void PlanCloseConfirmsOnlyBusy()
    {
        TerminalTabController tabs = Controller();
        TerminalTab tab = tabs.Open(Guid.NewGuid(), "a");
        TerminalClosePlan idle = tabs.PlanClose(tab.Id)!;
        Harness.Check(!idle.ShouldConfirm, "Idle 不确认");
        Harness.Check(idle.IsLast, "唯一标签");
        tabs.SetState(tab.Id, TerminalTabState.Connected);
        TerminalClosePlan busy = tabs.PlanClose(tab.Id)!;
        Harness.Check(busy.ShouldConfirm, "已连接必须确认");
        Harness.Equal(TerminalTabState.Connected, busy.State, "计划带状态");
        Harness.Equal(null, tabs.PlanClose("nope"), "未知 id 返回 null");
    }

    private static void CapAtMaxTabs()
    {
        TerminalTabController tabs = Controller();
        for (int index = 0; index < TerminalTabController.MaxTabs; index++)
            tabs.Open(Guid.NewGuid(), "t" + index);
        Harness.Throws<InvalidOperationException>(
            () => tabs.Open(Guid.NewGuid(), "overflow"), "第 7 个标签必须拒绝");
    }

    private static void DuplicateIdsAreRejected()
    {
        var tabs = new TerminalTabController(() => "same");
        tabs.Open(Guid.NewGuid(), "a");
        // 工厂永远返回 "same"：第二次 Open 的 NewId 重试 8 次后必须抛。
        Harness.Throws<InvalidOperationException>(
            () => tabs.Open(Guid.NewGuid(), "b"), "重复 id 必须拒绝");
    }
}
