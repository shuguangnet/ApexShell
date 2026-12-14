// src/Mobile/Platforms/Android/AndroidDocumentPicker.cs（新增）
using Android.App;
using Android.Content;
using Android.Provider;

namespace ApexShell.Mobile.Platform.Storage;

/// <summary>
/// SAF 文件选择/保存。
/// <para>
/// 刻意不调用 <c>TakePersistableUriPermission</c>：单次操作结束即失去对用户文件的访问权。
/// 这是主动的隐私收紧，代价是「重试」需要用户重新选择（配置变更/进程重启后 URI 授权仍在同一
/// 任务内有效，足够覆盖一次传输）。
/// </para>
/// </summary>
internal sealed class AndroidDocumentPicker
{
    internal static async Task<Android.Net.Uri?> OpenAsync(Activity activity, string[] mimeTypes,
        CancellationToken cancellationToken)
    {
        using var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType(mimeTypes.Length == 1 ? mimeTypes[0] : "*/*");
        if (mimeTypes.Length > 1) intent.PutExtra(Intent.ExtraMimeTypes, mimeTypes);
        intent.PutExtra(Intent.ExtraAllowMultiple, false);

        Intent? data = await AndroidActivityResultRelay
            .StartAsync(activity, intent, AndroidActivityResultRelay.OpenDocumentRequest, cancellationToken)
            .ConfigureAwait(false);
        return data?.Data;
    }

    internal static async Task<Android.Net.Uri?> CreateAsync(Activity activity, string mimeType, string fileName,
        CancellationToken cancellationToken)
    {
        using var intent = new Intent(Intent.ActionCreateDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType(mimeType);
        intent.PutExtra(Intent.ExtraTitle, fileName);

        Intent? data = await AndroidActivityResultRelay
            .StartAsync(activity, intent, AndroidActivityResultRelay.CreateDocumentRequest, cancellationToken)
            .ConfigureAwait(false);
        return data?.Data;
    }
}
