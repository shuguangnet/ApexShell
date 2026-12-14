using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.MonitorChecks;

internal static class ProcessChecks
{
    internal static void Run()
    {
        FilterMatchesNameAndPid();
        DefaultSortIsCpuDescending();
        ExplicitSorts();
        PagingIsClamped();
        MobilePagingUsesSmallPages();
        SelectionSurvivesRefresh();
        TerminationRefusesInit();
        TerminationRequestCarriesIdentity();
        Harness.Pass("MonitorProcessFilter / MonitorProcessTermination");
    }

    private static ProcessInfo[] Sample() =>
    [
        Fixtures.Process(1, "systemd", 0.1, 0.5, 1024),
        Fixtures.Process(230, "sample service", 12.5, 2.0, 20480),
        Fixtures.Process(450, "nginx", 3.0, 1.0, 8192)
    ];

    private static void FilterMatchesNameAndPid()
    {
        MonitorProcessPage page = MonitorProcessFilter.Apply(Sample(), new MonitorProcessQuery(Filter: "SAMPLE"));
        Harness.Equal(1, page.Matching, "名称搜索不区分大小写");
        Harness.Equal(230, page.Rows[0].Id, "命中 PID 230");

        page = MonitorProcessFilter.Apply(Sample(), new MonitorProcessQuery(Filter: "45"));
        Harness.Equal(1, page.Matching, "PID 子串搜索");
        Harness.Equal(450, page.Rows[0].Id, "命中 PID 450");

        page = MonitorProcessFilter.Apply(Sample(), new MonitorProcessQuery(Filter: "   "));
        Harness.Equal(3, page.Matching, "空白筛选 = 全部");

        page = MonitorProcessFilter.Apply(Sample(), new MonitorProcessQuery(Filter: "不存在的进程"));
        Harness.Equal(0, page.Matching, "无匹配");
        Harness.Equal(0, page.Rows.Count, "无匹配行");
        Harness.Equal(1, page.PageCount, "无匹配时页数仍为 1（避免 0 页）");
    }

    private static void DefaultSortIsCpuDescending()
    {
        MonitorProcessPage page = MonitorProcessFilter.Apply(Sample(), MonitorProcessQuery.Default);
        Harness.Sequence(new[] { 230, 450, 1 }, page.Rows.Select(process => process.Id), "默认按 CPU 降序（与 ps --sort=-pcpu 一致）");
    }

    private static void ExplicitSorts()
    {
        MonitorProcessPage page = MonitorProcessFilter.Apply(Sample(),
            new MonitorProcessQuery(Sort: MonitorProcessSortKey.Resident, Descending: false));
        Harness.Sequence(new[] { 1, 450, 230 }, page.Rows.Select(process => process.Id), "RSS 升序");

        page = MonitorProcessFilter.Apply(Sample(),
            new MonitorProcessQuery(Sort: MonitorProcessSortKey.Name, Descending: false));
        Harness.Sequence(new[] { 450, 230, 1 }, page.Rows.Select(process => process.Id), "名称升序（nginx < sample service < systemd）");

        page = MonitorProcessFilter.Apply(Sample(),
            new MonitorProcessQuery(Sort: MonitorProcessSortKey.Id, Descending: true));
        Harness.Sequence(new[] { 450, 230, 1 }, page.Rows.Select(process => process.Id), "PID 降序");

        page = MonitorProcessFilter.Apply(Sample(),
            new MonitorProcessQuery(Sort: MonitorProcessSortKey.Memory, Descending: true));
        Harness.Sequence(new[] { 230, 450, 1 }, page.Rows.Select(process => process.Id), "内存 % 降序");

        // 同分值 tie-break：按 PID 升序，保证每 3 秒刷新列表不跳动。
        ProcessInfo[] ties =
        [
            Fixtures.Process(900, "b", 5, 1),
            Fixtures.Process(300, "a", 5, 1),
            Fixtures.Process(600, "c", 5, 1)
        ];
        page = MonitorProcessFilter.Apply(ties, MonitorProcessQuery.Default);
        Harness.Sequence(new[] { 300, 600, 900 }, page.Rows.Select(process => process.Id), "同 CPU 时按 PID 升序（稳定）");
    }

    private static void PagingIsClamped()
    {
        ProcessInfo[] many = Enumerable.Range(2, 1200)
            .Select(index => Fixtures.Process(index, "proc" + index, index, 0))
            .ToArray();

        MonitorProcessPage page = MonitorProcessFilter.Apply(many, new MonitorProcessQuery(PageSize: 1000));
        Harness.Equal(2, page.PageCount, "1200 项 / 1000 = 2 页");
        Harness.Equal(1000, page.Rows.Count, "第 1 页 1000 行");
        Harness.Equal(0, page.PageIndex, "第 1 页索引 0");
        Harness.Check(page.HasNext, "有下一页");
        Harness.Check(!page.HasPrevious, "第 1 页没有上一页");

        page = MonitorProcessFilter.Apply(many, new MonitorProcessQuery(PageSize: 1000, PageIndex: 1));
        Harness.Equal(200, page.Rows.Count, "第 2 页 200 行");
        Harness.Check(page.HasPrevious, "第 2 页有上一页");
        Harness.Check(!page.HasNext, "第 2 页没有下一页");

        page = MonitorProcessFilter.Apply(many, new MonitorProcessQuery(PageSize: 1000, PageIndex: 99));
        Harness.Equal(1, page.PageIndex, "越界索引夹到最后一页");

        page = MonitorProcessFilter.Apply(many, new MonitorProcessQuery(PageSize: 5000));
        Harness.Equal(1000, page.Rows.Count, "PageSize 夹到 1000（与 Core 的 head -n 1000 对齐）");

        page = MonitorProcessFilter.Apply(many, new MonitorProcessQuery(PageSize: 0));
        Harness.Equal(1000, page.Rows.Count, "PageSize 0 回退到默认 1000");

        Harness.Equal(1200, page.Total, "Total 是原始行数");
    }

    private static void MobilePagingUsesSmallPages()
    {
        // 评审阻断项 1(a)：手机一页 50 行（1000 行 = 20 页，翻页有意义），
        // 每 3 秒刷新的 CollectionChanged 从 1000 次降到 50 次。
        Harness.Equal(50, MonitorProcessQuery.MobilePageSize, "移动端页大小 50");
        Harness.Check(MonitorProcessQuery.MobilePageSize <= MonitorProcessQuery.MaxPageSize, "不超过硬上限 1000");
        Harness.Check(MonitorProcessQuery.MobilePageSize < MonitorProcessQuery.DefaultPageSize,
            "移动端页大小小于远端上限口径（1000）");

        ProcessInfo[] many = Enumerable.Range(2, 1200)
            .Select(index => Fixtures.Process(index, "proc" + index, index, 0))
            .ToArray();

        MonitorProcessPage page = MonitorProcessFilter.Apply(many,
            new MonitorProcessQuery(PageSize: MonitorProcessQuery.MobilePageSize));
        Harness.Equal(24, page.PageCount, "1200 / 50 = 24 页");
        Harness.Equal(50, page.Rows.Count, "第 1 页 50 行");
        Harness.Check(page.HasNext, "50 行一页时第 1 页有下一页（不再闲置）");

        page = MonitorProcessFilter.Apply(many,
            new MonitorProcessQuery(PageSize: MonitorProcessQuery.MobilePageSize, PageIndex: 23));
        Harness.Equal(23, page.PageIndex, "最后一页索引 23");
        Harness.Equal(50, page.Rows.Count, "最后一页 50 行");
        Harness.Check(!page.HasNext, "最后一页没有下一页");
    }

    private static void SelectionSurvivesRefresh()
    {
        // 评审阻断项 1(b)：每 3 秒重建行时必须按 (Id, StartTime) 保住选中。
        ProcessInfo selected = Fixtures.Process(230, "sample service", 12.5, 2.0, 20480);
        ProcessInfo[] refreshed =
        [
            Fixtures.Process(450, "nginx", 3.0, 1.0, 8192),
            Fixtures.Process(230, "sample service", 13.0, 2.1, 21000)   // 同一进程的新一帧
        ];

        ProcessInfo? restored = MonitorProcessSelection.Resolve(refreshed, selected);
        Harness.Check(restored is not null, "同 (Id, StartTime) 在新页里能找到");
        Harness.Equal(230, restored!.Id, "PID 保持");
        Harness.Equal(13.0, restored.Cpu, "恢复的是新一帧实例（CPU 已更新）");
        Harness.Check(!ReferenceEquals(restored, selected), "恢复的是新实例，不是旧对象");

        // PID 被复用：同 Id 但 lstart 不同 → 绝不恢复（否则确认框指向的 PID 可能已是另一个进程）
        ProcessInfo stale = new(230, 1, 1, "Tue Dec 2 09:00:00 2025", "sample service", 1024);
        Harness.Check(MonitorProcessSelection.Resolve([Fixtures.Process(230, "other")], stale) is null,
            "PID 复用（StartTime 不同）不恢复选中");

        // 翻页后旧选中不在当前页
        Harness.Check(MonitorProcessSelection.Resolve([Fixtures.Process(450, "nginx")], selected) is null,
            "不在当前页则不恢复");
        Harness.Check(MonitorProcessSelection.Resolve(refreshed, null) is null, "没有旧选中时返回 null");
        Harness.Check(MonitorProcessSelection.Resolve([], selected) is null, "空页返回 null");
    }

    private static void TerminationRefusesInit()
    {
        MonitorTerminationRefusedException error = Harness.Throws<MonitorTerminationRefusedException>(
            () => MonitorProcessTermination.Validate("host", Fixtures.Process(1, "systemd")),
            "PID 1 必须拒绝");
        Harness.Equal(MonitorTerminationRefusal.InitProcess, error.Refusal, "拒绝原因 InitProcess");

        Harness.Throws<MonitorTerminationRefusedException>(
            () => MonitorProcessTermination.Validate("host", Fixtures.Process(0, "kernel")),
            "PID 0 必须拒绝");

        Harness.Throws<MonitorTerminationRefusedException>(
            () => MonitorProcessTermination.Validate("host", Fixtures.Process(-5, "weird")),
            "负 PID 必须拒绝");

        Harness.Throws<MonitorTerminationRefusedException>(
            () => MonitorProcessTermination.Validate("host", null),
            "未选择进程必须拒绝");

        MonitorTerminationRefusedException missingStart = Harness.Throws<MonitorTerminationRefusedException>(
            () => MonitorProcessTermination.Validate("host", new ProcessInfo(230, 1, 1, "", "x")),
            "缺少启动时间必须拒绝");
        Harness.Equal(MonitorTerminationRefusal.InvalidStartTime, missingStart.Refusal, "拒绝原因 InvalidStartTime");
    }

    private static void TerminationRequestCarriesIdentity()
    {
        MonitorTerminationRequest request = MonitorProcessTermination.Validate(
            "  ", Fixtures.Process(230, "sample service", 12.5, 2.0, 20480));

        Harness.Equal("服务器", request.HostName, "空主机名回退为「服务器」");
        Harness.Equal(230, request.Id, "PID");
        Harness.Equal("sample service", request.Name, "进程名");
        Harness.Equal("Mon Dec 1 10:11:12 2025", request.StartTime, "lstart 原样带给 Core 做防复用校验");

        string confirm = MonitorProcessTermination.ConfirmText(request);
        Harness.Check(confirm.Contains("sample service", StringComparison.Ordinal), "确认文案含进程名");
        Harness.Check(confirm.Contains("230", StringComparison.Ordinal), "确认文案含 PID");
        Harness.Check(confirm.Contains("服务器", StringComparison.Ordinal), "确认文案含主机名");
        Harness.Check(confirm.Contains("SIGTERM", StringComparison.Ordinal) || confirm.Contains("终止信号", StringComparison.Ordinal),
            "确认文案说明动作");

        MonitorTerminationRequest named = MonitorProcessTermination.Validate("web-01", Fixtures.Process(230, "sample service"));
        Harness.Equal("web-01", named.HostName, "主机名原样保留");
    }
}
