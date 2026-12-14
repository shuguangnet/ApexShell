// tests/MobileTerminal/Harness.cs（新增）
using System.Security.Cryptography;
using System.Text;

internal static class Harness
{
    private static int checks;

    internal static int Checks => checks;

    internal static void Check(bool condition, string message)
    {
        checks++;
        if (!condition) throw new Exception("FAIL: " + message);
    }

    internal static void Equal<T>(T expected, T actual, string message) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual),
            $"{message} (expected {expected}, actual {actual})");

    internal static void NotEqual<T>(T unexpected, T actual, string message) =>
        Check(!EqualityComparer<T>.Default.Equals(unexpected, actual), $"{message} (both {actual})");

    internal static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, string message)
    {
        T[] left = expected.ToArray();
        T[] right = actual.ToArray();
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

    internal static string Temp(string prefix)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"apex-t5-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static string Sha256File(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    internal static void Cleanup(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>轮询等待条件成立（最多 <paramref name="timeoutMs"/>）。避免用固定 sleep 造成 flaky。</summary>
    internal static async Task WaitUntilAsync(Func<bool> condition, string message, int timeoutMs = 3000)
    {
        int waited = 0;
        while (!condition())
        {
            if (waited >= timeoutMs) throw new Exception($"FAIL: {message} (timeout {timeoutMs}ms)");
            await Task.Delay(10).ConfigureAwait(false);
            waited += 10;
        }
        checks++;
    }

    /// <summary>把 UTF-8 字节流解码成字符串（用于断言"跨分片不乱码"）。</summary>
    internal static string Text(IEnumerable<byte[]> blocks) =>
        Encoding.UTF8.GetString(blocks.SelectMany(block => block).ToArray());
}
