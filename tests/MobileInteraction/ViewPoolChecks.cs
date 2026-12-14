// tests/MobileInteraction/ViewPoolChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class ViewPoolChecks
{
    internal static async Task RunAsync()
    {
        await CreatesActiveAndNext();
        await EvictsFarTab();
        await GenerationIncrementsOnRebuild();
        await RejectsFrozenGeneration();
        await RejectsWrongId();
        await DiscardClearsGeneration();
        await CreateFailureKeepsExisting();
        await DisposeReleasesAll();
        await CapOneEvictsNeighbour();
        Harness.Pass("ViewPool: create active+next / evict far / generation / reject frozen+wrong id / discard / failure / dispose / cap 1");
    }

    private static async Task CreatesActiveAndNext()
    {
        var factory = new FakeViewFactory();
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(2), factory);
        TerminalPoolApplyResult result = await pool.ApplyAsync(["A", "B", "C", "D"], "B", CancellationToken.None);
        Harness.Sequence(new[] { "B", "C" }, result.Keep, "keep = 活跃 + 下一个");
        Harness.Sequence(new[] { "B", "C" }, result.Created, "两个都要创建");
        Harness.Sequence(Array.Empty<string>(), result.Evicted, "初始无驱逐");
        Harness.Sequence(new[] { "B", "C" }, pool.LiveTabs.OrderBy(x => x, StringComparer.Ordinal), "live 就是 B/C");
    }

    private static async Task EvictsFarTab()
    {
        var factory = new FakeViewFactory();
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(2), factory);
        await pool.ApplyAsync(["A", "B", "C", "D"], "B", CancellationToken.None);
        FakePoolView evictedView = factory.Views[1];   // C
        TerminalPoolApplyResult result = await pool.ApplyAsync(["A", "B", "C", "D"], "A", CancellationToken.None);
        Harness.Sequence(new[] { "C" }, result.Evicted, "C 被驱逐");
        Harness.Sequence(new[] { "A" }, result.Created, "A 被创建");
        Harness.Sequence(new[] { "B" }, result.Reused, "B 复用");
        Harness.Check(evictedView.Detached, "被驱逐的视图已 Detach");
        Harness.Check(evictedView.Disposed, "被驱逐的视图已 Dispose");
    }

    private static async Task GenerationIncrementsOnRebuild()
    {
        var factory = new FakeViewFactory();
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(1), factory);
        await pool.ApplyAsync(["A", "B"], "A", CancellationToken.None);
        Harness.Equal(1, pool.GenerationOf("A"), "首次代数 1");
        await pool.ApplyAsync(["A", "B"], "B", CancellationToken.None);   // A 被驱逐
        Harness.Equal(0, pool.LiveCount, "上限 1：切到 B 后只有 1 个视图");
        await pool.ApplyAsync(["A", "B"], "A", CancellationToken.None);   // A 重建
        Harness.Equal(2, pool.GenerationOf("A"), "重建后代数 2");
        Harness.Equal(1, pool.LiveCount, "上限 1：只有 A");
    }

    private static async Task RejectsFrozenGeneration()
    {
        var factory = new FakeViewFactory { FreezeGeneration = true };
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(1), factory);
        await pool.ApplyAsync(["A"], "A", CancellationToken.None);
        await Harness.ThrowsAsync<InvalidOperationException>(
            () => pool.ApplyAsync(["A", "B"], "B", CancellationToken.None),
            "代数不递增必须拒绝");
    }

    private static async Task RejectsWrongId()
    {
        var factory = new FakeViewFactory { ReturnWrongId = true };
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(1), factory);
        await Harness.ThrowsAsync<InvalidOperationException>(
            () => pool.ApplyAsync(["A"], "A", CancellationToken.None),
            "工厂返回错误 Id 必须拒绝");
    }

    private static async Task DiscardClearsGeneration()
    {
        var factory = new FakeViewFactory();
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(1), factory);
        await pool.ApplyAsync(["A"], "A", CancellationToken.None);
        Harness.Check(await pool.DiscardAsync("A", CancellationToken.None), "Discard 成功");
        Harness.Equal(0, pool.GenerationOf("A"), "代数记录被清除");
        Harness.Equal(0, pool.LiveCount, "live 为空");
        Harness.Check(!await pool.DiscardAsync("A", CancellationToken.None), "再次 Discard 返回 false");
    }

    private static async Task CreateFailureKeepsExisting()
    {
        var factory = new FakeViewFactory { FailOn = "B" };
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(2), factory);
        await pool.ApplyAsync(["A"], "A", CancellationToken.None);
        await Harness.ThrowsAsync<IOException>(
            () => pool.ApplyAsync(["A", "B"], "A", CancellationToken.None),
            "创建失败必须抛出");
        Harness.Sequence(new[] { "A" }, pool.LiveTabs, "已存在的 A 保留");
    }

    private static async Task DisposeReleasesAll()
    {
        var factory = new FakeViewFactory();
        var pool = new TerminalViewPool(new TerminalViewPoolPolicy(2), factory);
        await pool.ApplyAsync(["A", "B"], "A", CancellationToken.None);
        await pool.DisposeAsync();
        foreach (FakePoolView view in factory.Views)
        {
            Harness.Check(view.Detached, "Dispose 时 Detach：" + view.Id);
            Harness.Check(view.Disposed, "Dispose 时释放：" + view.Id);
        }
        Harness.Equal(0, pool.LiveCount, "live 清空");
    }

    private static async Task CapOneEvictsNeighbour()
    {
        var factory = new FakeViewFactory();
        await using var pool = new TerminalViewPool(new TerminalViewPoolPolicy(1), factory);
        TerminalPoolApplyResult first = await pool.ApplyAsync(["A", "B"], "A", CancellationToken.None);
        Harness.Sequence(new[] { "A" }, first.Keep, "上限 1 只保留活跃");
        TerminalPoolApplyResult second = await pool.ApplyAsync(["A", "B"], "B", CancellationToken.None);
        Harness.Sequence(new[] { "A" }, second.Evicted, "切到 B 时 A 被驱逐");
        Harness.Sequence(new[] { "B" }, pool.LiveTabs, "只剩 B");
    }
}
