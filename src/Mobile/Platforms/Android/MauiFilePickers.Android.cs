using Android.App;
using ApexShell.Mobile.Platform.Storage;
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;

namespace ApexShell.Mobile.Platform.Files;

/// <summary>
/// Android：<c>ACTION_OPEN_DOCUMENT</c> / <c>ACTION_CREATE_DOCUMENT</c> → T3 的 SAF 适配器。
/// 每次操作只持有一次 URI 权限，操作结束即释放（T3 §2.7：**不**申请持久 URI 授权）。
/// </summary>
internal static partial class MauiFilePickers
{
    internal static partial async Task<IFileSource?> PickSourceAsync(CancellationToken cancellationToken)
    {
        Activity? activity = Platform.CurrentActivity;
        if (activity is null) return null;

        Android.Net.Uri? uri = await AndroidDocumentPicker
            .OpenAsync(activity, ["*/*"], cancellationToken)
            .ConfigureAwait(false);
        if (uri is null) return null;

        // 必须 ContentResolver + Activity 上下文；Uri 只活到本次上传结束。
        return new AndroidSafSource(activity, uri);
    }

    internal static partial async Task<IFileDestination?> PickDestinationAsync(string suggestedName,
        CancellationToken cancellationToken)
    {
        Activity? activity = Platform.CurrentActivity;
        if (activity is null) return null;

        string mime = Android.Webkit.MimeTypeMap.GetSingleton()
            .GetMimeTypeFromExtension(Path.GetExtension(suggestedName).TrimStart('.').ToLowerInvariant())
            ?? "application/octet-stream";

        Android.Net.Uri? uri = await AndroidDocumentPicker
            .CreateAsync(activity, mime, suggestedName, cancellationToken)
            .ConfigureAwait(false);
        return uri is null ? null : new AndroidSafDestination(activity, uri);
    }

    /// <summary>
    /// Android **不**走延迟导出：目标在下载前就选好了（<see cref="PickDestinationAsync"/>），
    /// 字节由 <see cref="IFileStaging.CommitAsync"/> 直接写进 SAF。因此队列不会进入
    /// <c>AwaitingExport</c> 分支，这里只需返回 <c>false</c> 做纵深防御。
    /// </summary>
    internal static partial Task<bool> ExportStagedAsync(string stagedPath, string suggestedName,
        CancellationToken cancellationToken) => Task.FromResult(false);
}
