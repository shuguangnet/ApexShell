using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.Platform.Files;

/// <summary>
/// 平台选择器的薄门面：**只做"选一个来源/目标"这一件事**，把所有 SAF / security-scoped
/// 细节留在 T3 已交付的 <c>AndroidDocumentPicker</c> / <c>IosDocumentPicker</c> 与
/// <c>AndroidSafSource</c> / <c>AndroidSafDestination</c> / <c>IosSecurityScopedSource</c> 里。
/// <para>
/// T8 刻意**不**自己实现选择器：
/// <list type="bullet">
/// <item>Android 的 <c>ACTION_OPEN_DOCUMENT</c> / <c>ACTION_CREATE_DOCUMENT</c> 与
///       <c>ActivityResult</c> 中继已在 T3 §4.5.2 落地；</item>
/// <item>iOS 的 <c>UIDocumentPickerViewController</c> + <c>StartAccessingSecurityScopedResource</c>
///       成对 Start/Stop 也在 T3 §4.5.1（每次调用新建 TCS、主线程呈现）。</item>
/// </list>
/// 重复实现会带来第二套权限/生命周期 bug，且违反"MAUI 层只做 3 个方法的平台适配"（T3 D-3）。
/// </para>
/// </summary>
internal static partial class MauiFilePickers
{
    /// <summary>选择一个上传来源；<c>null</c> = 用户取消（不是错误）。</summary>
    internal static partial Task<IFileSource?> PickSourceAsync(CancellationToken cancellationToken);

    /// <summary>为下载选一个导出目标（Android SAF create-document）；iOS 返回 <c>null</c>。</summary>
    internal static partial Task<IFileDestination?> PickDestinationAsync(string suggestedName, CancellationToken cancellationToken);

    /// <summary>
    /// 把**已下载到暂存**的文件导出到用户位置（iOS 的 <c>UIDocumentPicker</c> 导出模式）。
    /// Android 返回 <c>false</c>：它走 <see cref="PickDestinationAsync"/> + <see cref="IFileStaging.CommitAsync"/>。
    /// </summary>
    internal static partial Task<bool> ExportStagedAsync(string stagedPath, string suggestedName,
        CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="ISftpExportTarget"/> 的 MAUI 实现：把平台的"导出暂存文件"能力包成队列认识的接口。
/// <para>
/// 它同时提供下载前的目标选择（Android），因此页面只需要一个入口，不必区分平台。
/// </para>
/// </summary>
internal sealed class MauiExportTarget : ISftpExportTarget
{
    public Task<bool> ExportAsync(string stagedPath, string suggestedName, CancellationToken cancellationToken) =>
        MauiFilePickers.ExportStagedAsync(stagedPath, suggestedName, cancellationToken);

    /// <summary>Android 先选目标；iOS 返回 <c>null</c>（下载完再导出）。</summary>
    internal static Task<IFileDestination?> PickDestinationForDownloadAsync(string suggestedName,
        CancellationToken cancellationToken) => MauiFilePickers.PickDestinationAsync(suggestedName, cancellationToken);
}
