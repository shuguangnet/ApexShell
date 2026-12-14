// src/MobileSecurity/Storage/IFileDestination.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 用户选择的目标（Android SAF create-document / iOS security-scoped 保存 URL）。
/// <see cref="OpenWriteAsync"/> 的覆盖语义由平台决定：SAF 的 "wt" 模式截断，iOS 需先删除/截断。
/// </summary>
public interface IFileDestination
{
    string DisplayName { get; }

    Task<Stream> OpenWriteAsync(CancellationToken cancellationToken);
}
