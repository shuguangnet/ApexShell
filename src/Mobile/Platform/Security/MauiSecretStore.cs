// src/Mobile/Platform/Security/MauiSecretStore.cs（新增）
using Microsoft.Maui.Storage;

namespace ApexShell.Mobile.Platform.Security;

internal sealed class MauiSecretStore(ISecureStorage storage) : ApexShell.Mobile.Security.ISecretStore
{
    public Task<string?> GetAsync(string key, CancellationToken cancellationToken) =>
        // ISecureStorage.GetAsync 在条目不存在时返回 null；条目无法解密时由平台实现抛异常。
        // 两种语义分别映射到 KeyAccessStatus.Missing / Unreadable，见 KeyProtectorBase。
        storage.GetAsync(key);

    public Task SetAsync(string key, string value, CancellationToken cancellationToken) =>
        storage.SetAsync(key, value);

    public Task<bool> RemoveAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(storage.Remove(key));
}
