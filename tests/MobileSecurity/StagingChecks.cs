// tests/MobileSecurity/StagingChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class StagingChecks
{
    internal static async Task RunAsync()
    {
        await StagesSmallFileAsync();
        await RejectsOversizeDeclaredLengthAsync();
        await RejectsOversizeActualLengthAsync();
        await CancellationLeavesNoResidueAsync();
        await PurgeRemovesOwnedOrphansOnlyAsync();
        await EnforcesSpaceFloorAsync();
        await RejectsForeignPathsAsync();
        await ReserveValidatesExtensionAsync();
        await CommitDeletesOnSuccessKeepsOnFailureAsync();
        Harness.Pass("staging: 512MB cap (declared+actual), cancel cleanup, purge scope, space floor, traversal");
    }

    private static PrivateDirectoryStaging NewStaging(string tag, long? available = 10L * 1024 * 1024 * 1024,
        long maxSingleFile = PrivateDirectoryStaging.DefaultMaxSingleFileBytes, long reserve = 0) =>
        new(Path.Combine(Harness.Temp(tag), "staging"), new FixedSpaceProbe(available), maxSingleFile, reserve);

    private static async Task StagesSmallFileAsync()
    {
        var staging = NewStaging("stage-ok");
        byte[] payload = [1, 2, 3, 4, 5];

        var staged = await staging.StageAsync(new FakeSource("a.txt", payload), CancellationToken.None);

        Harness.Equal(5L, staged.Length, "Length 必须等于实际写入字节");
        Harness.Equal("a.txt", staged.DisplayName, "DisplayName 必须保留原展示名");
        Harness.Check(staging.Root == Path.GetDirectoryName(staged.Path), "文件必须落在 staging 根内");
        Harness.Check(File.ReadAllBytes(staged.Path).SequenceEqual(payload), "内容必须一致");
        Harness.Equal(1, staging.Measure().Files, "占用必须计入");

        staging.Release(staged.Path);
        Harness.Equal(0, staging.Measure().Files, "Release 后必须清零");
    }

    private static async Task RejectsOversizeDeclaredLengthAsync()
    {
        var staging = NewStaging("stage-declared", maxSingleFile: 1024);
        var source = new FakeSource("big.bin", new byte[2048], declaredLength: 4096);

        await Harness.ThrowsAsync<StagingLimitException>(
            () => staging.StageAsync(source, CancellationToken.None), "声明超限必须立刻拒绝");
        Harness.Equal(0, staging.Measure().Files, "拒绝后不得留下文件");
        Harness.Equal(0, source.Opens, "声明超限时不应打开来源（快失败）");
    }

    private static async Task RejectsOversizeActualLengthAsync()
    {
        var staging = NewStaging("stage-actual", maxSingleFile: 1024);

        // 声明 100 字节、实际 1 MB：验证「边写边计数」而不是信 Length。
        var lying = new LyingSource(new EndlessStream(1024 * 1024));

        await Harness.ThrowsAsync<StagingLimitException>(
            () => staging.StageAsync(lying, CancellationToken.None), "实际超限必须在写入过程中中止");
        Harness.Equal(0, staging.Measure().Files, "中止后必须删除半成品（finally）");
    }

    private sealed class LyingSource(Stream stream) : IFileSource
    {
        public string DisplayName => "liar.bin";
        public long? Length => 100;                       // 撒谎
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => Task.FromResult(stream);
    }

    private static async Task CancellationLeavesNoResidueAsync()
    {
        var staging = NewStaging("stage-cancel");
        using var cts = new CancellationTokenSource();
        var source = new FakeSource("slow.bin", new byte[512 * 1024]);

        cts.CancelAfter(TimeSpan.FromMilliseconds(1));
        try
        {
            await staging.StageAsync(new SlowSource(source, cts.Token), cts.Token);
            // 极快机器上可能在取消前就完成 —— 那样也算通过（只要没残留）。
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }

        Harness.Equal(0, staging.Measure().Files, "取消后 staging 必须为空");
    }

    private sealed class SlowSource(IFileSource inner, CancellationToken token) : IFileSource
    {
        public string DisplayName => inner.DisplayName;
        public long? Length => inner.Length;
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => inner.OpenReadAsync(token);
    }

    private static async Task PurgeRemovesOwnedOrphansOnlyAsync()
    {
        var staging = NewStaging("stage-purge");
        var first = await staging.StageAsync(new FakeSource("a", [1]), CancellationToken.None);
        var second = await staging.StageAsync(new FakeSource("b", [2]), CancellationToken.None);
        Harness.Equal(2, staging.Measure().Files, "预置两个孤儿");

        // 非自身命名：Purge 必须保留（防止误删其他组件/系统写入 Cache 的内容）。
        string foreign = Path.Combine(staging.Root, "keep-me.txt");
        await File.WriteAllTextAsync(foreign, "not ours");

        var result = staging.Purge(olderThan: null);

        Harness.Equal(2, result.Deleted, "必须删掉两个孤儿");
        Harness.Equal(1, result.Kept, "必须保留外来文件");
        Harness.Check(File.Exists(foreign), "外来文件必须仍在");
        Harness.Check(!File.Exists(first.Path) && !File.Exists(second.Path), "孤儿必须被删除");

        // 时间窗：新的不删。
        var fresh = await staging.StageAsync(new FakeSource("c", [3]), CancellationToken.None);
        var windowed = staging.Purge(DateTimeOffset.UtcNow.AddHours(-1));
        Harness.Equal(0, windowed.Deleted, "时间窗内的文件不得删除");
        Harness.Check(File.Exists(fresh.Path), "新文件必须保留");
    }

    private static async Task EnforcesSpaceFloorAsync()
    {
        // 可用 1000 字节，余量 500 → 需求 600 必须被拒。
        var staging = new PrivateDirectoryStaging(Path.Combine(Harness.Temp("stage-space"), "staging"),
            new FixedSpaceProbe(1000), maxSingleFileBytes: 10_000, reserveBytes: 500);

        await Harness.ThrowsAsync<StagingSpaceException>(
            () => staging.StageAsync(new FakeSource("x", new byte[600]), CancellationToken.None),
            "空间不足必须拒绝（含安全余量）");
        Harness.Equal(0, staging.Measure().Files, "拒绝后不得留下文件");

        // 探测失败（null）时必须放行（只靠上限）。
        var unknown = new PrivateDirectoryStaging(Path.Combine(Harness.Temp("stage-space2"), "staging"),
            new FixedSpaceProbe(null), maxSingleFileBytes: 10_000);
        var staged = await unknown.StageAsync(new FakeSource("y", new byte[600]), CancellationToken.None);
        Harness.Equal(600L, staged.Length, "探测不可用时必须按上限放行");
    }

    private static async Task RejectsForeignPathsAsync()
    {
        var staging = NewStaging("stage-foreign");
        var staged = await staging.StageAsync(new FakeSource("a", [1]), CancellationToken.None);

        // 释放一个根外路径：必须静默拒绝（不能删别人的文件）。
        string outside = Path.Combine(Path.GetDirectoryName(staging.Root)!, "outside.txt");
        await File.WriteAllTextAsync(outside, "x");
        staging.Release(outside);
        Harness.Check(File.Exists(outside), "根外文件不得被 Release 删除");

        // 提交一个根外路径：必须抛。
        await Harness.ThrowsAsync<StagingException>(
            () => staging.CommitAsync(new FakeDestination(), outside, CancellationToken.None),
            "Commit 必须拒绝根外路径");

        // 穿越尝试：即使文件名带 ../，落盘名仍是自身模式。
        var tricky = await staging.StageAsync(new FakeSource("../../evil.txt", [1, 2]), CancellationToken.None);
        Harness.Check(staging.Root == Path.GetDirectoryName(tricky.Path), "落盘必须仍在 staging 根内");
        Harness.Check(!tricky.Path.Contains(".."), "落盘路径不得包含 ..");

        staging.Release(staged.Path);
        staging.Release(tricky.Path);
    }

    private static async Task ReserveValidatesExtensionAsync()
    {
        var staging = NewStaging("stage-reserve");
        string path = await staging.ReserveAsync(".apexbak", CancellationToken.None);
        Harness.Check(path.EndsWith(".apexbak", StringComparison.Ordinal), "扩展名必须保留（WorkspaceBackup 会校验）");
        Harness.Check(staging.Root == Path.GetDirectoryName(path), "预留路径必须在 staging 根内");

        await Harness.ThrowsAsync<ArgumentException>(
            () => staging.ReserveAsync("../evil", CancellationToken.None), "扩展名不得含路径分隔符");
        await Harness.ThrowsAsync<ArgumentException>(
            () => staging.ReserveAsync(".APEXBAK", CancellationToken.None), "扩展名必须是小写");
        await Harness.ThrowsAsync<ArgumentException>(
            () => staging.ReserveAsync(".toolongextension", CancellationToken.None), "扩展名不得超过 8 字符");
    }

    private static async Task CommitDeletesOnSuccessKeepsOnFailureAsync()
    {
        var staging = NewStaging("stage-commit");
        var staged = await staging.StageAsync(new FakeSource("a", [9, 8, 7]), CancellationToken.None);

        var ok = new FakeDestination();
        await staging.CommitAsync(ok, staged.Path, CancellationToken.None);
        Harness.Check(!File.Exists(staged.Path), "成功交付后必须删除暂存");
        Harness.Check(ok.Buffer.ToArray().SequenceEqual(new byte[] { 9, 8, 7 }), "交付内容必须一致");

        var second = await staging.StageAsync(new FakeSource("b", [1]), CancellationToken.None);
        await Harness.ThrowsAsync<IOException>(
            () => staging.CommitAsync(new FakeDestination(failOnOpen: true), second.Path, CancellationToken.None),
            "交付失败必须抛出");
        Harness.Check(File.Exists(second.Path), "交付失败时暂存必须保留（允许重试）");
        staging.Release(second.Path);
        Harness.Equal(0, staging.Measure().Files, "显式 Release 后必须清空");
    }
}
