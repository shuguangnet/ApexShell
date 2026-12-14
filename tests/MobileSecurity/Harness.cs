// tests/MobileSecurity/Harness.cs（新增）
using System.Security.Cryptography;
using System.Text;

internal static class Harness
{
    private static int checks;

    internal static string Temp(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"apex-mobile-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static void Check(bool condition, string message)
    {
        checks++;
        if (!condition) throw new Exception("FAIL: " + message);
    }

    internal static void Equal<T>(T expected, T actual, string message) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{message} (expected {expected}, actual {actual})");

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

    internal static string Sha256File(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    internal static string Sha256Directory(string directory) => string.Join("\n",
        new DirectoryInfo(directory).EnumerateFiles()
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => $"{f.Name}:{Sha256File(f.FullName)}:{f.Length}"));

    internal static int Checks => checks;
}

/// <summary>ISecretStore 的内存替身：记录写入/删除次数，用于断言「失败路径不写存储」。</summary>
internal sealed class InMemorySecretStore : ApexShell.Mobile.Security.ISecretStore
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);

    internal int Writes { get; private set; }
    internal int Deletes { get; private set; }
    internal IReadOnlyDictionary<string, string> Snapshot => values;
    internal Exception? ThrowOnGet { get; set; }

    public Task<string?> GetAsync(string key, CancellationToken cancellationToken)
    {
        if (ThrowOnGet is { } error) return Task.FromException<string?>(error);
        return Task.FromResult(values.TryGetValue(key, out var value) ? value : null);
    }

    public Task SetAsync(string key, string value, CancellationToken cancellationToken)
    {
        Writes++;
        values[key] = value;
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAsync(string key, CancellationToken cancellationToken)
    {
        Deletes++;
        return Task.FromResult(values.Remove(key));
    }

    internal void Seed(string key, string value) => values[key] = value;
}

/// <summary>用内存存储构造的 KeyProtector（生产子类只换 ISecretStore，语义完全相同）。</summary>
internal sealed class TestKeyProtector(InMemorySecretStore store, ApexShell.Mobile.Security.IBiometricGate? gate = null)
    : ApexShell.Mobile.Security.KeyProtectorBase(store, gate);

/// <summary>可编排的生物识别门。</summary>
internal sealed class FakeBiometricGate(bool available, ApexShell.Mobile.Security.BiometricVerdict verdict)
    : ApexShell.Mobile.Security.IBiometricGate
{
    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(available);
    public Task<ApexShell.Mobile.Security.BiometricVerdict> AuthenticateAsync(string reason, CancellationToken cancellationToken) =>
        Task.FromResult(verdict);
}

/// <summary>可编排的来源：声明长度与实际长度可以不一致，用来验证「不信 Length」。</summary>
internal sealed class FakeSource(string name, byte[] payload, long? declaredLength = null)
    : ApexShell.Mobile.Security.IFileSource
{
    internal int Opens { get; private set; }

    public string DisplayName => name;
    public long? Length => declaredLength ?? payload.Length;

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken)
    {
        Opens++;
        return Task.FromResult<Stream>(new MemoryStream(payload, writable: false));
    }
}

/// <summary>永远产生数据的流（用于「声明 1 KB 实际 10 MB」的上限测试）。</summary>
internal sealed class EndlessStream(long totalBytes) : Stream
{
    private long remaining = totalBytes;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (remaining <= 0) return 0;
        int write = (int)Math.Min(count, remaining);
        Array.Clear(buffer, offset, write);
        remaining -= write;
        return write;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>目标：写入内存，或按需抛异常（导出/交付失败注入）。</summary>
internal sealed class FakeDestination(bool failOnOpen = false) : ApexShell.Mobile.Security.IFileDestination
{
    internal MemoryStream Buffer { get; } = new();
    public string DisplayName => "fake-target";

    public Task<Stream> OpenWriteAsync(CancellationToken cancellationToken)
    {
        if (failOnOpen) return Task.FromException<Stream>(new IOException("injected destination failure"));
        Buffer.SetLength(0);
        return Task.FromResult<Stream>(new NonDisposingStream(Buffer));
    }

    private sealed class NonDisposingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}

/// <summary>IArchiveWriter 的故障注入实现。</summary>
internal sealed class FaultyArchiveWriter(bool fail) : ApexShell.Mobile.Security.IArchiveWriter
{
    internal int Calls { get; private set; }

    public void Export(string directory, string target, string password, SshWorkbench.Core.BackupSummary counts)
    {
        Calls++;
        if (fail) throw new IOException("injected export failure");
        SshWorkbench.Core.WorkspaceBackup.Export(directory, target, password, counts);
    }
}

/// <summary>可用空间探测替身。</summary>
internal sealed class FixedSpaceProbe(long? available) : ApexShell.Mobile.Security.IFreeSpaceProbe
{
    public long? AvailableBytes(string directory) => available;
}
