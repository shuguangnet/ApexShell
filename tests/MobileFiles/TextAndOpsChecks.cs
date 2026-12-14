using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.FilesChecks;

/// <summary>文本预览/编辑与远端文件操作。</summary>
internal static class TextAndOpsChecks
{
    internal static async Task RunAsync()
    {
        await TextEditingAsync().ConfigureAwait(false);
        await FileOperationsAsync().ConfigureAwait(false);
        Harness.Pass("SftpTextDocumentService / SftpFileOperations");
    }

    private static async Task TextEditingAsync()
    {
        var session = new FakeFileSession();
        var sessions = new FakeSessions("tab-1", session);
        var text = new SftpTextDocumentService(sessions);

        Harness.Check(SftpTextDocumentService.CanEdit(FakeFileSession.File("/a.txt", 10)), "小文件可编辑");
        Harness.Check(!SftpTextDocumentService.CanEdit(FakeFileSession.File("/a.bin", SftpTextDocumentService.MaxTextBytes + 1)),
            "超过 4 MiB 只能下载");
        Harness.Check(!SftpTextDocumentService.CanEdit(FakeFileSession.Folder("/d")), "目录不可编辑");
        Harness.Check(!SftpTextDocumentService.CanEdit(FakeFileSession.Link("/l")), "链接不可编辑");
        Harness.Check(!SftpTextDocumentService.CanEdit(null), "null 不可编辑");

        RemoteDocument opened = await text.OpenAsync(
            FakeFileSession.File("/home/u/notes.txt", 16), "utf-8", CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, session.OpenTextCalls, "打开一次远端文件");
        Harness.Equal("hello", opened.Text, "文本来自 Core 的 OpenTextAsync");
        Harness.Equal("utf-8", opened.Encoding.WebName, "编码保持不变");

        await Harness.ThrowsAsync<IOException>(
            () => text.OpenAsync(FakeFileSession.File("/home/u/big.txt", SftpTextDocumentService.MaxTextBytes + 1),
                "utf-8", CancellationToken.None), "超过 4 MiB 在打开前就被拒").ConfigureAwait(false);
        Harness.Equal(1, session.OpenTextCalls, "被拒的请求不会打到 Core");

        await Harness.ThrowsAsync<IOException>(
            () => text.OpenAsync(FakeFileSession.Folder("/home/u/dir"), "utf-8", CancellationToken.None),
            "目录被拒").ConfigureAwait(false);
        await Harness.ThrowsAsync<IOException>(
            () => text.OpenAsync(FakeFileSession.Link("/home/u/link"), "utf-8", CancellationToken.None),
            "符号链接被拒").ConfigureAwait(false);

        RemoteDocument saved = await text.SaveAsync(opened, "hello\nworld", CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, session.SaveTextCalls, "保存写回一次");
        Harness.Equal("hello\nworld", saved.Text, "写回返回新的文档（新的 SHA-256 由 Core 给出）");

        session.SaveTextError = new IOException("服务器文件已被其他人修改，未覆盖。请复制编辑内容，重新打开文件后合并。");
        IOException conflict = await Harness.ThrowsAsync<IOException>(
            () => text.SaveAsync(opened, "changed", CancellationToken.None), "冲突必须上抛").ConfigureAwait(false);
        Harness.Check(conflict.Message.Contains("已被其他人修改", StringComparison.Ordinal), "冲突文案原样透出");
    }

    private static async Task FileOperationsAsync()
    {
        var session = new FakeFileSession();
        var ops = new SftpFileOperations(new FakeSessions("tab-1", session));

        Harness.Equal("/home/u/new", await ops.CreateDirectoryAsync("/home/u", "new", CancellationToken.None)
            .ConfigureAwait(false), "新建目录返回路径");
        Harness.Equal("/home/u/empty.txt", await ops.CreateEmptyFileAsync("/home/u", "empty.txt", CancellationToken.None)
            .ConfigureAwait(false), "新建空文件返回路径");
        Harness.Sequence(["/home/u/new", "/home/u/empty.txt"], session.Created, "两个创建都走 Core 的方法（顺序按调用）");

        await Harness.ThrowsAsync<IOException>(
            () => ops.CreateDirectoryAsync("/home/u", "a/b", CancellationToken.None), "名字含 / 必须拒绝").ConfigureAwait(false);
        await Harness.ThrowsAsync<IOException>(
            () => ops.CreateDirectoryAsync("/home/u", "..", CancellationToken.None), ".. 必须拒绝").ConfigureAwait(false);

        RemoteEntry file = FakeFileSession.File("/home/u/notes.txt", 16);
        Harness.Equal("/home/u/old.txt", await ops.RenameAsync(file, "old.txt", CancellationToken.None)
            .ConfigureAwait(false), "重命名返回新路径");
        Harness.Sequence([("/home/u/notes.txt", "/home/u/old.txt")], session.Renamed, "重命名在同目录内");
        Harness.Equal("/home/u/notes.txt", await ops.RenameAsync(file, "notes.txt", CancellationToken.None)
            .ConfigureAwait(false), "同名重命名是空操作");
        Harness.Equal(1, session.Renamed.Count, "空操作不调用 Core");

        var entries = new[]
        {
            FakeFileSession.File("/home/u/a.txt", 1),
            FakeFileSession.Folder("/home/u/emptydir"),
            FakeFileSession.Link("/home/u/link"),
        };
        SftpDeletePlan plan = SftpFileOperations.PlanDelete(entries);
        Harness.Equal(3, plan.Entries.Count, "计划包含全部选中项");
        Harness.Equal(1, plan.Files, "文件数");
        Harness.Equal(1, plan.Directories, "目录数");
        Harness.Equal(1, plan.Links, "链接数");
        Harness.Check(plan.NeedsConfirmation, "非空选择需要确认");
        Harness.Check(plan.Summary(3).Contains("目录必须为空", StringComparison.Ordinal), "确认文案必须提示目录必须为空");
        Harness.Equal("删除「/home/u/a.txt」？文件会直接删除；目录必须为空。", plan.Summary(1), "单项确认文案");

        session.FailedRemovals.Add("/home/u/full");
        var mixed = new[]
        {
            FakeFileSession.File("/home/u/a.txt", 1),
            FakeFileSession.Folder("/home/u/full"),
        };
        SftpDeleteResult result = await ops.DeleteAsync(mixed, CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(1, result.Removed, "一项成功");
        Harness.Equal(1, result.Failures.Count, "非空目录作为逐项失败回报（不中断其余项）");
        Harness.Check(result.Failures[0].Reason.Contains("目录不为空", StringComparison.Ordinal), "保留服务端错误");
        Harness.Check(!result.AllRemoved, "AllRemoved=false");
        Harness.Sequence([("/home/u/a.txt", false), ("/home/u/full", true)], session.Removed,
            "目录按目录删、文件按文件删");
        SftpDeleteResult nothing = await ops.DeleteAsync([], CancellationToken.None).ConfigureAwait(false);
        Harness.Equal(0, nothing.Removed, "空选择不删除任何项");
        Harness.Equal(2, session.Removed.Count, "空选择零调用");

        await ops.SetModeAsync(file, "644", CancellationToken.None).ConfigureAwait(false);
        Harness.Sequence([("/home/u/notes.txt", "644")], session.Modes, "权限传给 Core");
        await Harness.ThrowsAsync<IOException>(
            () => ops.SetModeAsync(file, "888", CancellationToken.None), "非法八进制必须拒绝").ConfigureAwait(false);
        await Harness.ThrowsAsync<IOException>(
            () => ops.SetModeAsync(FakeFileSession.Link("/home/u/link"), "644", CancellationToken.None),
            "链接不允许改权限").ConfigureAwait(false);
        Harness.Equal(1, session.Modes.Count, "被拒的权限请求不会打到 Core");
    }
}
