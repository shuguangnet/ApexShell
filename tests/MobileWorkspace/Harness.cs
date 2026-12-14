// tests/MobileWorkspace/Harness.cs（新增）
using System.Security.Cryptography;
using System.Text;
using SshWorkbench.Core;

internal static class Harness
{
    private static int checks;

    internal static int Checks => checks;

    internal static string Temp(string prefix)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"apex-t4-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static void Check(bool condition, string message)
    {
        checks++;
        if (!condition) throw new Exception("FAIL: " + message);
    }

    internal static void Equal<T>(T expected, T actual, string message) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{message} (expected {expected}, actual {actual})");

    internal static void NotEqual<T>(T unexpected, T actual, string message) =>
        Check(!EqualityComparer<T>.Default.Equals(unexpected, actual), $"{message} (both {actual})");

    internal static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, string message)
    {
        var left = expected.ToArray();
        var right = actual.ToArray();
        Check(left.Length == right.Length && left.SequenceEqual(right),
            $"{message} (expected [{string.Join(", ", left)}], actual [{string.Join(", ", right)}])");
    }

    internal static T Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T error) { checks++; return error; }
        catch (Exception error) { throw new Exception($"FAIL: {message} (threw {error.GetType().Name}: {error.Message})"); }
        throw new Exception($"FAIL: {message} (no exception)");
    }

    internal static async Task<T> ThrowsAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T error) { checks++; return error; }
        catch (Exception error) { throw new Exception($"FAIL: {message} (threw {error.GetType().Name}: {error.Message})"); }
        throw new Exception($"FAIL: {message} (no exception)");
    }

    internal static void Pass(string text) => Console.WriteLine("PASS " + text);

    internal static string Sha256File(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>目录指纹：文件名 + 长度 + 内容哈希（排序后拼接）。用于断言「Data 一字未动」。</summary>
    internal static string Fingerprint(string directory) => string.Join("\n",
        new DirectoryInfo(directory).EnumerateFiles()
            .OrderBy(file => file.Name, StringComparer.Ordinal)
            .Select(file => $"{file.Name}:{file.Length}:{Sha256File(file.FullName)}"));

    /// <summary>清理临时目录（失败不抛：测试清理不应掩盖真实失败）。</summary>
    internal static void Cleanup(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
