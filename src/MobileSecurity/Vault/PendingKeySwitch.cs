// src/MobileSecurity/Vault/PendingKeySwitch.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 「header 正在被重包」的持久标记。**只含时间戳与用途字符串，不含任何秘密**。
/// <para>
/// 为什么需要它：导出流程有 5 次 PBKDF2（约 1–5 秒的窗口，低端机更长）。在这个窗口里
/// App 被系统回收 → header 停在用户主密码。下次启动如果只看到「设备密钥打不开」，
/// 文案会误导（用户以为是密钥丢了）。标记让 <see cref="VaultService"/> 说清楚
/// 「上次导出未结束，请输入主密码」。
/// </para>
/// <para>
/// 标记文件的写入必须是 fsync 的（<c>Flush(true)</c>），否则进程被杀时可能根本没落盘。
/// </para>
/// </summary>
public static class PendingKeySwitch
{
    private const int MaxAgeHours = 24;

    public static void Begin(string path, string purpose)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string body = $"v1\n{DateTimeOffset.UtcNow:O}\n{purpose}\n";
            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file);
            writer.Write(body);
            writer.Flush();
            file.Flush(flushToDisk: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 标记只是体验优化：写不了也不能阻断导出（导出本身的原子性由 ChangePassword 保证）。
            Console.Error.WriteLine($"pending-key-switch marker not written: {error.GetType().Name}");
        }
    }

    public static bool Exists(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);

            // 超过 24h 的标记视为无效（防止一次失败让 App 永远提示恢复）。
            if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(MaxAgeHours))
            {
                TryDelete(path);
                return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public static void Clear(string path) => TryDelete(path);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
