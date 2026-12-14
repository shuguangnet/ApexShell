// tests/MobileResilience/MemoryChecks.cs（新增）
using ApexShell.Mobile.Security.Resilience;

internal static class MemoryChecks
{
    internal static void Run()
    {
        var policy = new MemoryPressurePolicy();
        string[] tabs = ["a", "b", "c"];
        string[] live = ["a", "b"];

        // Normal：什么都不做
        MemoryPressureDecision normal = policy.Decide(MemoryPressureLevel.Normal, "a", tabs, live);
        Harness.True(normal.IsEmpty, "Normal 不驱逐、不收缩");

        // Moderate：驱逐非激活视图，保留历史（回放不丢）
        MemoryPressureDecision moderate = policy.Decide(MemoryPressureLevel.Moderate, "a", tabs, live);
        Harness.Sequence(new[] { "b" }, moderate.EvictViews, "Moderate 只驱逐非激活视图");
        Harness.Equal(0, moderate.HistoryBudgetBytes.Count, "Moderate 不动历史缓冲（保留最近回放）");
        Harness.Equal(MemoryPressureLevel.Moderate, moderate.Level, "级别原样返回");

        // Critical：驱逐 + 把非激活标签的历史收缩到 128KB
        MemoryPressureDecision critical = policy.Decide(MemoryPressureLevel.Critical, "a", tabs, live);
        Harness.Sequence(new[] { "b" }, critical.EvictViews, "Critical 仍只驱逐非激活视图（活跃标签是用户正在看的）");
        Harness.Equal(2, critical.HistoryBudgetBytes.Count, "Critical 收缩两个非激活标签");
        Harness.Equal(128 * 1024, critical.HistoryBudgetBytes["b"], "b = 128KB");
        Harness.Equal(128 * 1024, critical.HistoryBudgetBytes["c"], "c = 128KB");
        Harness.False(critical.HistoryBudgetBytes.ContainsKey("a"), "活跃标签不收缩");

        // 没有活跃标签（例如锁屏后）：全部驱逐/收缩
        MemoryPressureDecision all = policy.Decide(MemoryPressureLevel.Critical, null, tabs, live);
        Harness.Sequence(new[] { "a", "b" }, all.EvictViews, "无活跃标签时全部驱逐");
        Harness.Equal(3, all.HistoryBudgetBytes.Count, "无活跃标签时全部收缩");

        // 空标签列表
        Harness.True(policy.Decide(MemoryPressureLevel.Critical, null, Array.Empty<string>(), Array.Empty<string>()).IsEmpty,
            "没有标签时是空决策");

        // Android TrimMemory 名称映射（任务书要求的 4 个级别）
        Harness.Equal(MemoryPressureLevel.Moderate, MemoryPressureMap.FromAndroidTrimLevel("RunningLow"), "RunningLow → Moderate");
        Harness.Equal(MemoryPressureLevel.Moderate, MemoryPressureMap.FromAndroidTrimLevel("UiHidden"), "UiHidden → Moderate");
        Harness.Equal(MemoryPressureLevel.Critical, MemoryPressureMap.FromAndroidTrimLevel("RunningCritical"), "RunningCritical → Critical");
        Harness.Equal(MemoryPressureLevel.Critical, MemoryPressureMap.FromAndroidTrimLevel("Complete"), "Complete → Critical");
        Harness.Equal(MemoryPressureLevel.Normal, MemoryPressureMap.FromAndroidTrimLevel("RunningModerate"), "RunningModerate → Normal");
        Harness.Equal(MemoryPressureLevel.Normal, MemoryPressureMap.FromAndroidTrimLevel("Background"), "Background → Normal");
        Harness.Equal(MemoryPressureLevel.Normal, MemoryPressureMap.FromAndroidTrimLevel(null), "null → Normal");
        Harness.Equal(MemoryPressureLevel.Normal, MemoryPressureMap.FromAndroidTrimLevel("SomethingNew"), "未知级别 → Normal（不误驱逐）");

        // 预算
        var budget = new SessionMemoryBudget();
        Harness.Equal(512 * 1024, budget.HistoryBytesFor(MemoryPressureLevel.Normal, activeTab: false), "常规 512KB");
        Harness.Equal(128 * 1024, budget.HistoryBytesFor(MemoryPressureLevel.Critical, activeTab: false), "Critical 后台 128KB");
        Harness.Equal(512 * 1024, budget.HistoryBytesFor(MemoryPressureLevel.Critical, activeTab: true), "活跃标签永远 512KB");
        Harness.Equal(2, budget.MaxLiveViews, "活跃视图上限 2（与 T5 TerminalViewPoolPolicy 默认值一致）");

        long expected = (2L * 512 * 1024) + (1L * 128 * 1024);
        Harness.Equal(expected, budget.EstimateManagedFootprintBytes(2, 1, MemoryPressureLevel.Normal),
            "2 标签 + 1 活跃视图 = 2×512KB + 128KB");

        // 参数与边界
        Harness.Throws<ArgumentOutOfRangeException>(
            () => new SessionMemoryBudget(2, 64 * 1024, 128 * 1024), "Critical 档不得大于常规档");
        Harness.Throws<ArgumentOutOfRangeException>(
            () => new SessionMemoryBudget(0), "活跃视图上限不得为 0");
        Harness.Throws<ArgumentOutOfRangeException>(
            () => budget.EstimateManagedFootprintBytes(1, 3, MemoryPressureLevel.Normal), "活跃视图超上限");
        Harness.Throws<ArgumentOutOfRangeException>(
            () => new SessionMemoryBudget(2, 8 * 1024, 8 * 1024), "历史缓冲低于 T5 下限（32KB）");

        Harness.Pass("Memory：两级驱逐 / 128KB 收缩 / TrimMemory 映射 / 预算与边界");
    }
}
