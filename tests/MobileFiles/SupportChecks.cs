using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.FilesChecks;

/// <summary>纯函数层：路径/名字策略、筛选排序、权限、布局。</summary>
internal static class SupportChecks
{
    internal static void Run()
    {
        PathPolicy();
        RemoteNames();
        StagingExtensions();
        ListingOptions();
        Permissions();
        Layout();
        Harness.Pass("SftpPathPolicy / SftpDirectoryListing / SftpPermissions / SftpPaneLayoutPolicy");
    }

    private static RemoteEntry File(string path, long size = 0, int hour = 0) =>
        new(Path.GetFileName(path), path, false, false, size,
            new DateTime(2024, 1, 1, hour, 0, 0, DateTimeKind.Utc));

    private static RemoteEntry Folder(string path) =>
        new(Path.GetFileName(path), path, true, false, 0, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    private static void PathPolicy()
    {
        const string home = "/home/u";
        Harness.Equal("/home/u", SftpPathPolicy.ResolvePath(null, home, "~"), "~ → 家目录");
        Harness.Equal("/home/u/logs", SftpPathPolicy.ResolvePath(null, home, "~/logs"), "~/x → 家目录子路径");
        Harness.Equal("/home/u/logs", SftpPathPolicy.ResolvePath(home, home, "logs"), "相对路径基于当前目录");
        Harness.Equal("/home/etc", SftpPathPolicy.ResolvePath("/home/u", home, "../etc"), ".. 折叠");
        Harness.Equal("/home/u", SftpPathPolicy.ResolvePath(null, home, "/home/u/"), "尾随 / 被折叠");
        Harness.Equal("/home/u", SftpPathPolicy.ResolvePath(null, home, "//home//./u"), "重复 / 与 . 被折叠");
        Harness.Equal("/", SftpPathPolicy.Fold("/../.."), ".. 不会越过根");
        Harness.Equal("/a b/c", SftpPathPolicy.Fold("/a b/c"), "空格不是分隔符");

        Harness.Throws<IOException>(() => SftpPathPolicy.ResolvePath(null, null, "~"), "家目录未知时 ~ 必须拒绝");
        Harness.Equal("/home/u/rel", SftpPathPolicy.ResolvePath(null, home, "rel"), "无当前目录时相对路径基于家目录");
        Harness.Throws<IOException>(() => SftpPathPolicy.ResolvePath(null, null, "rel"), "当前目录与家目录都未知时必须拒绝");
        Harness.Throws<IOException>(() => SftpPathPolicy.ResolvePath(null, home, "/a\nb"), "控制字符必须拒绝");
        Harness.Throws<IOException>(() => SftpPathPolicy.ResolvePath(null, home, new string('a', 9000)), "超长路径必须拒绝");
        Harness.Throws<IOException>(() => SftpPathPolicy.Fold("relative/path"), "Fold 只接受绝对路径");
    }

    private static void RemoteNames()
    {
        Harness.Check(SftpPathPolicy.IsValidName("notes.txt", out _), "普通名字合法");
        Harness.Check(SftpPathPolicy.IsValidName("数据 备份.tar.gz", out _), "UTF-8 名字合法");
        Harness.Check(!SftpPathPolicy.IsValidName(null, out _), "null 非法");
        Harness.Check(!SftpPathPolicy.IsValidName(string.Empty, out _), "空串非法");
        Harness.Check(!SftpPathPolicy.IsValidName(".", out _), ". 非法");
        Harness.Check(!SftpPathPolicy.IsValidName("..", out _), ".. 非法");
        Harness.Check(!SftpPathPolicy.IsValidName("a/b", out _), "含 / 非法");
        Harness.Check(!SftpPathPolicy.IsValidName("a\tb", out _), "含控制字符非法");
        Harness.Check(!SftpPathPolicy.IsValidName(new string('x', 256), out _), "超过 255 字节非法");
        Harness.Check(SftpPathPolicy.IsValidName(new string('x', 255), out _), "255 字节恰好合法");

        Harness.Equal("/home/u/a.txt", SftpPathPolicy.Child("/home/u", "a.txt"), "Child 拼接");
        Harness.Equal("/home/u/a.txt", SftpPathPolicy.Child("/home/u/", "a.txt"), "Child 容忍尾随 /");
        Harness.Throws<IOException>(() => SftpPathPolicy.Child("/home/u", "../etc/passwd"), "Child 拒绝穿越");

        Harness.Check(SftpPathPolicy.IsHidden(".bashrc"), ".bashrc 是隐藏项");
        Harness.Check(!SftpPathPolicy.IsHidden("bashrc"), "bashrc 不是隐藏项");
    }

    private static void StagingExtensions()
    {
        Harness.Equal(".txt", SftpPathPolicy.StagingExtension("notes.txt"), "普通扩展名");
        Harness.Equal(".txt", SftpPathPolicy.StagingExtension("NOTES.TXT"), "扩展名归一化为小写");
        Harness.Equal(".gz", SftpPathPolicy.StagingExtension("a.tar.gz"), "多段扩展名只取最后一段");
        Harness.Equal(string.Empty, SftpPathPolicy.StagingExtension("noext"), "无扩展名");
        Harness.Equal(string.Empty, SftpPathPolicy.StagingExtension("a.verylongextension"), "超过 8 字符退化为空");
        Harness.Equal(string.Empty, SftpPathPolicy.StagingExtension("a.b:c"), "含非法字符退化为空");
        Harness.Equal(string.Empty, SftpPathPolicy.StagingExtension(null), "null 退化为空");
    }

    private static void ListingOptions()
    {
        var entries = new List<RemoteEntry>
        {
            Folder("/d/z"),
            File("/d/a.txt", 10, 3),
            File("/d/b.bin", 900, 1),
            File("/d/.cfg", 5, 2),
        };

        SftpListingView all = SftpDirectoryListing.Apply(entries, new SftpListingOptions(ShowHidden: true));
        Harness.Sequence(["z", ".cfg", "a.txt", "b.bin"], all.Entries.Select(x => x.Name), "目录优先 + 名称序");
        Harness.Equal(4, all.Total, "Total = 过滤后的数量");

        SftpListingView hidden = SftpDirectoryListing.Apply(entries, new SftpListingOptions());
        Harness.Equal(3, hidden.Entries.Count, "默认不显示隐藏文件");

        SftpListingView bySize = SftpDirectoryListing.Apply(entries,
            new SftpListingOptions(ShowHidden: true, Sort: SftpSortMode.Size));
        Harness.Sequence(["z", ".cfg", "a.txt", "b.bin"], bySize.Entries.Select(x => x.Name), "按大小升序（目录恒在前）");

        SftpListingView byTimeDesc = SftpDirectoryListing.Apply(entries,
            new SftpListingOptions(ShowHidden: true, Sort: SftpSortMode.Modified, Descending: true));
        Harness.Sequence(["z", "a.txt", ".cfg", "b.bin"], byTimeDesc.Entries.Select(x => x.Name),
            "按时间倒序（目录仍在最前）");

        SftpListingView filtered = SftpDirectoryListing.Apply(entries,
            new SftpListingOptions(ShowHidden: true, Filter: " .BIN "));
        Harness.Sequence(["b.bin"], filtered.Entries.Select(x => x.Name), "筛选去空格且大小写不敏感");

        SftpListingView empty = SftpDirectoryListing.Apply(entries, new SftpListingOptions(Filter: "zzz"));
        Harness.Equal(0, empty.Entries.Count, "无匹配为空");
    }

    private static void Permissions()
    {
        Harness.Equal("644", SftpPermissions.ToDigits(true, true, false, true, false, false, true, false, false), "644");
        Harness.Equal("755", SftpPermissions.ToDigits(true, true, true, true, false, true, true, false, true), "755");
        Harness.Equal("000", SftpPermissions.ToDigits(false, false, false, false, false, false, false, false, false), "000");
        Harness.Equal("rw-r--r--", SftpPermissions.ToSymbolic(true, true, false, true, false, false, true, false, false),
            "符号展示");
        Harness.Equal("644", SftpPermissions.FromDisplayMode("-rw-r--r--"), "从 ListAsync 的 Mode 反解");
        Harness.Equal("755", SftpPermissions.FromDisplayMode("drwxr-xr-x"), "目录模式反解");
        Harness.Check(SftpPermissions.FromDisplayMode("short") is null, "非法模式返回 null");

        Harness.Check(SftpPermissions.TryNormalize("644", out string digits) && digits == "644", "合法三位八进制");
        Harness.Check(!SftpPermissions.TryNormalize("888", out _), "8 不是八进制位");
        Harness.Check(!SftpPermissions.TryNormalize("64", out _), "位数不足");
        Harness.Check(!SftpPermissions.TryNormalize("0644", out _), "四位被拒（Core 只收三位）");
        Harness.Check(!SftpPermissions.TryNormalize(null, out _), "null 被拒");
        Harness.Check(!SftpPermissions.TryNormalize("64a", out _), "字母被拒");
    }

    private static void Layout()
    {
        Harness.Equal(SftpPaneLayout.Single, SftpPaneLayoutPolicy.Decide(390, keyboardVisible: false), "手机单屏");
        Harness.Equal(SftpPaneLayout.Split, SftpPaneLayoutPolicy.Decide(1024, keyboardVisible: false), "平板分栏");
        Harness.Equal(SftpPaneLayout.Single, SftpPaneLayoutPolicy.Decide(1024, keyboardVisible: true), "键盘弹出回到单屏");
        Harness.Equal(SftpPaneLayout.Single, SftpPaneLayoutPolicy.Decide(0, keyboardVisible: false), "尺寸未知按单屏");

        Harness.Equal(SftpViewMode.Terminal,
            SftpPaneLayoutPolicy.Visible(SftpPaneLayout.Single, SftpViewMode.Files, panelOpen: false, keyboardVisible: false),
            "面板未打开时显示终端");
        Harness.Equal(SftpViewMode.Files,
            SftpPaneLayoutPolicy.Visible(SftpPaneLayout.Single, SftpViewMode.Files, panelOpen: true, keyboardVisible: false),
            "单屏切换到文件视图");
        Harness.Equal(SftpViewMode.Terminal,
            SftpPaneLayoutPolicy.Visible(SftpPaneLayout.Single, SftpViewMode.Files, panelOpen: true, keyboardVisible: true),
            "键盘弹出强制回到终端");
        Harness.Equal(SftpViewMode.Files,
            SftpPaneLayoutPolicy.Visible(SftpPaneLayout.Split, SftpViewMode.Files, panelOpen: false, keyboardVisible: false),
            "分栏时两栏都在，requested 只决定焦点");

        Harness.Equal(147d, SftpPaneLayoutPolicy.FilesHeight(0), "高度未知取最小高度");
        Harness.Equal(560d, SftpPaneLayoutPolicy.FilesHeight(1000), "默认 56%");
        Harness.Equal(147d, SftpPaneLayoutPolicy.FilesHeight(200), "空间不足时夹到最小高度");
        Harness.Equal(147d, SftpPaneLayoutPolicy.FilesHeight(1000, requestedHeightDp: 10), "用户拖得过小则夹到最小高度");
    }
}
