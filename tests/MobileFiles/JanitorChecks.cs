using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.FilesChecks;

/// <summary>
/// 暂存残片清扫：只删 Core 的 <c>.ssh-workbench-&lt;guid&gt;.partial</c>，且只删够旧的。
/// 这条用例是「Core 的 <c>TransferPlan.Partial</c> 落在暂存根目录、但不匹配 T3 的 OwnedName」
/// 这个真实缺口的回归测试（见设计文档 §2.6）。
/// </summary>
internal static class JanitorChecks
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "apex-t8-janitor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var staging = new FixedRootStaging(root);
            var janitor = new SftpStagingJanitor(staging);

            string oldPartial = Path.Combine(root, ".ssh-workbench-" + Guid.NewGuid().ToString("N") + ".partial");
            string freshPartial = Path.Combine(root, ".ssh-workbench-" + Guid.NewGuid().ToString("N") + ".partial");
            string lookalikeShort = Path.Combine(root, ".ssh-workbench-abc.partial");
            string lookalikeUpper = Path.Combine(root, ".ssh-workbench-" + Guid.NewGuid().ToString("N").ToUpperInvariant() + ".partial");
            string unrelated = Path.Combine(root, "user-file.txt");
            string owned = Path.Combine(root, "0199999999999999999-" + Guid.NewGuid().ToString("N") + ".txt");

            foreach (string path in new[] { oldPartial, freshPartial, lookalikeShort, lookalikeUpper, unrelated, owned })
                File.WriteAllText(path, "x");

            File.SetLastWriteTimeUtc(oldPartial, DateTime.UtcNow.AddHours(-48));
            File.SetLastWriteTimeUtc(lookalikeShort, DateTime.UtcNow.AddHours(-48));
            File.SetLastWriteTimeUtc(lookalikeUpper, DateTime.UtcNow.AddHours(-48));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddHours(-48));
            File.SetLastWriteTimeUtc(owned, DateTime.UtcNow.AddHours(-48));

            Harness.Check(SftpStagingJanitor.IsPartialName(Path.GetFileName(oldPartial)), "识别合法残片名");
            Harness.Check(!SftpStagingJanitor.IsPartialName(Path.GetFileName(lookalikeShort)), "拒绝非 32 位 hex");
            Harness.Check(!SftpStagingJanitor.IsPartialName(Path.GetFileName(lookalikeUpper)), "拒绝大写 hex");
            Harness.Check(!SftpStagingJanitor.IsPartialName("user-file.txt"), "拒绝无关文件");
            Harness.Check(!SftpStagingJanitor.IsPartialName(null), "拒绝 null");

            int deleted = janitor.SweepPartials(DateTimeOffset.UtcNow.AddHours(-24));
            Harness.Equal(1, deleted, "只删 1 个够旧的合法残片");
            Harness.Check(!File.Exists(oldPartial), "旧残片已删");
            Harness.Check(File.Exists(freshPartial), "新残片保留（可能正在传输）");
            Harness.Check(File.Exists(lookalikeShort), "相似名保留");
            Harness.Check(File.Exists(lookalikeUpper), "大写 hex 保留");
            Harness.Check(File.Exists(unrelated), "用户文件保留");
            Harness.Check(File.Exists(owned), "T3 自己的暂存文件不由本类处理（交给 Purge）");

            SftpStagingSweepResult sweep = janitor.Sweep(DateTimeOffset.UtcNow.AddHours(-24));
            Harness.Equal(0, sweep.PartialsDeleted, "第二次清扫无残片");
            Harness.Check(!sweep.ChangedAnything, "ChangedAnything=false");

            Harness.Equal(0, new SftpStagingJanitor(new FixedRootStaging(Path.Combine(root, "missing"))).SweepPartials(),
                "根目录不存在时安全返回 0");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
        Harness.Pass("SftpStagingJanitor");
    }

    /// <summary>只提供 <see cref="IFileStaging.Root"/> 的最小实现（清扫只用到 Root 与 Purge）。</summary>
    private sealed class FixedRootStaging(string root) : IFileStaging
    {
        public long MaxSingleFileBytes => 512L * 1024 * 1024;

        public string Root { get; } = root;

        public Task<StagedFile> StageAsync(IFileSource source, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string> ReserveAsync(string extension, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CommitAsync(IFileDestination destination, string stagedPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void Release(string stagedPath) { }

        public StagingPurgeResult Purge(DateTimeOffset? olderThan = null) => new(0, 0, 0);

        public StagingUsage Measure() => new(0, 0);
    }
}
