// src/MobileSecurity/Security/ISecretStore.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 平台秘密存储的最小抽象。移动端实现见 <c>MauiSecretStore</c>（包 <c>ISecureStorage</c>），
/// 单元测试实现见 <c>InMemorySecretStore</c>。
/// 只暴露「读/写/删」三件事，避免把 MAUI 的类型泄漏进可测层。
/// </summary>
public interface ISecretStore
{
    /// <summary>不存在时返回 null（不得抛「未找到」异常）。</summary>
    Task<string?> GetAsync(string key, CancellationToken cancellationToken);

    Task SetAsync(string key, string value, CancellationToken cancellationToken);

    /// <summary>删除条目；不存在返回 false（幂等）。</summary>
    Task<bool> RemoveAsync(string key, CancellationToken cancellationToken);
}
