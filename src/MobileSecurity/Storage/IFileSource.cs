// src/MobileSecurity/Storage/IFileSource.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 用户选中的「来源」（Android SAF URI / iOS security-scoped URL）。
/// 实现方负责成对调用 Start/StopAccessingSecurityScopedResource（iOS），
/// 或单次 URI 授权的打开与释放（Android）。
/// <para>
/// <see cref="Length"/> 可能为 null（SAF 不保证提供 <c>OpenableColumns.Size</c>），
/// 因此 <see cref="IFileStaging"/> 必须在复制过程中**边写边计数**，不能只信 Length。
/// </para>
/// </summary>
public interface IFileSource
{
    /// <summary>展示名（远端/本地提示用）；**绝不**用于生成路径。</summary>
    string DisplayName { get; }

    long? Length { get; }

    /// <summary>打开读取流。调用方负责 Dispose（using）。可被调用一次。</summary>
    Task<Stream> OpenReadAsync(CancellationToken cancellationToken);
}
