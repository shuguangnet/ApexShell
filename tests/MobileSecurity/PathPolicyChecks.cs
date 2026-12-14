// tests/MobileSecurity/PathPolicyChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class PathPolicyChecks
{
    internal static void Run()
    {
        SanitizesReservedAndIllegalNames();
        RejectsTraversal();
        TruncatesByUtf8Bytes();
        DetectsInside();
        Harness.Pass("path policy: reserved names, illegal chars, traversal, UTF-8 truncation");
    }

    private static void SanitizesReservedAndIllegalNames()
    {
        var policy = new MobilePathPolicy();

        Harness.Equal("_CON", policy.SanitizeFileName("CON"), "CON 必须加前缀");
        Harness.Equal("_con.txt", policy.SanitizeFileName("con.txt"), "con.txt 必须加前缀（保留名忽略扩展名）");
        Harness.Equal("_COM1", policy.SanitizeFileName("COM1"), "COM1 必须加前缀");
        Harness.Equal("_LPT9.tar.gz", policy.SanitizeFileName("LPT9.tar.gz"), "LPT9.* 必须加前缀");
        Harness.Equal("_CONIN$", policy.SanitizeFileName("CONIN$"), "CONIN$ 必须加前缀");
        Harness.Equal("a_b_c_d_e_f_g_h_i", policy.SanitizeFileName("a:b*c?d\"e<f>g|h\\i"), "非法字符必须替换");
        Harness.Equal("_", policy.SanitizeFileName("..."), "全点必须退化为 _");
        Harness.Equal("_", policy.SanitizeFileName("   "), "全空白必须退化为 _");
        Harness.Equal("report.pdf", policy.SanitizeFileName("  report.pdf  "), "首尾空白必须裁剪");
        Harness.Check(!policy.SanitizeFileName("a\u0000b").Contains('\0'), "控制字符必须被替换");
    }

    private static void RejectsTraversal()
    {
        var policy = new MobilePathPolicy();
        string root = Path.Combine(Path.GetTempPath(), "apex-policy-root");
        Directory.CreateDirectory(root);

        // 行为说明（这是刻意的设计，不是遗漏）：
        //   SanitizeFileName 会把 '/' 与 '\\' 替换成 '_'，所以 CombineInside 对
        //   "../../etc/passwd" **不会抛**，而是返回一个根内的安全文件名。
        //   真正的穿越只能来自「外部构造好的路径」，由 IsInside / ValidateStagingPath 拦截。
        string combined = policy.CombineInside(root, "../../etc/passwd");
        Harness.Check(policy.IsInside(root, combined), "净化后的结果必须仍在根内");
        Harness.Equal(".._.._etc_passwd", Path.GetFileName(combined), "分隔符必须被替换成 _");
        Harness.Check(!combined.Contains(".." + Path.DirectorySeparatorChar),
            "净化后不得残留可穿越的父目录段");

        Harness.Check(!policy.IsInside(root, Path.Combine(root, "..", "outside")), "父目录必须判定为外部");
        Harness.Check(policy.IsInside(root, Path.Combine(root, "sub", "x")), "子目录必须判定为内部");

        Harness.Throws<StagingException>(
            () => policy.ValidateStagingPath(Path.Combine(root, "..", "outside.bin"), root),
            "根外路径必须被 ValidateStagingPath 拒绝");
        Harness.Throws<StagingException>(
            () => policy.ValidateStagingPath(Path.Combine(root, "sub", "x.bin"), root),
            "子目录必须被 ValidateStagingPath 拒绝（平铺）");
    }

    private static void TruncatesByUtf8Bytes()
    {
        var policy = new MobilePathPolicy();
        string longName = new string('a', 500) + ".txt";
        string sanitized = policy.SanitizeFileName(longName);
        Harness.Check(System.Text.Encoding.UTF8.GetByteCount(sanitized) <= 200,
            $"截断后 UTF-8 字节数必须 ≤ 200（实际 {System.Text.Encoding.UTF8.GetByteCount(sanitized)}）");

        string chinese = string.Concat(Enumerable.Repeat("文件", 200));
        string cut = policy.SanitizeFileName(chinese);
        Harness.Check(System.Text.Encoding.UTF8.GetByteCount(cut) <= 200, "中文名必须按字节截断");
        Harness.Check(!cut.Contains('\uFFFD'), "截断不得切坏代理对/码点");
    }

    private static void DetectsInside()
    {
        var sensitive = new MobilePathPolicy(caseSensitive: true);
        Harness.Check(sensitive.IsCaseSensitive, "构造参数必须生效");

        string root = Path.Combine(Path.GetTempPath(), "apex-policy-case");
        Directory.CreateDirectory(root);
        Harness.Throws<StagingException>(
            () => sensitive.ValidateStagingPath(Path.Combine(root, "a", "b.bin"), root),
            "子目录路径不得通过暂存路径校验（暂存只允许平铺文件）");
        Harness.Throws<StagingException>(
            () => sensitive.ValidateStagingPath(Path.Combine(root, "a:b"), root), "冒号必须被拒绝");
    }
}
