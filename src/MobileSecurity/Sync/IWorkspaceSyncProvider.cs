// src/MobileSecurity/Sync/IWorkspaceSyncProvider.cs（新增，只有契约）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 预留的同步边界。**当前没有任何实现**，`SyncPolicy.Enabled` 恒为 false。
/// <para>
/// 刻意设计成「整目录上传/下载」而不是「增量同步」：`.apexbak` 已经是可验证的完整快照，
/// 增量同步会引入合并冲突（两个端同时改同一连接），而冲突解决必然要读写明文配置 —— 与 T3 的
/// 「密钥只在设备内」原则冲突。将来若要做，也应先做「加密快照互传」而不是字段级合并。
/// </para>
/// </summary>
public interface IWorkspaceSyncProvider
{
    string Id { get; }

    /// <summary>上传一份**已加密**的快照（实现方不得解密）。</summary>
    Task UploadAsync(string encryptedArchivePath, CancellationToken cancellationToken);

    /// <summary>下载一份**已加密**的快照到指定路径（实现方不得解密）。</summary>
    Task DownloadAsync(string destinationArchivePath, CancellationToken cancellationToken);
}

public sealed class SyncDisabledException() : InvalidOperationException("云端同步未启用。");

/// <summary>默认（也是唯一）实现：任何调用都抛。DI 里注册它，确保不存在「误接线」。</summary>
public sealed class DisabledSyncProvider : IWorkspaceSyncProvider
{
    public string Id => "disabled";
    public Task UploadAsync(string encryptedArchivePath, CancellationToken cancellationToken) =>
        Task.FromException(new SyncDisabledException());
    public Task DownloadAsync(string destinationArchivePath, CancellationToken cancellationToken) =>
        Task.FromException(new SyncDisabledException());
}

public static class SyncPolicy
{
    /// <summary>编译期常量：false。任何 `if (SyncPolicy.Enabled)` 分支都会被 JIT 消除。</summary>
    public const bool Enabled = false;

    /// <summary>唯一的 provider 注册点。</summary>
    public static IWorkspaceSyncProvider CreateProvider() => new DisabledSyncProvider();
}
