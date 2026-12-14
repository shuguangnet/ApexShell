using ApexShell.Mobile.Platform.Storage;
using ApexShell.Mobile.Security;
using Foundation;
using UIKit;

namespace ApexShell.Mobile.Platform.Files;

/// <summary>
/// iOS：选择器全部复用 T3 的 <c>IosDocumentPicker</c>（每次调用新建 TCS、主线程呈现、
/// security-scoped 流在关闭时成对 Stop）。
/// <para>
/// **平台差异（必须在文档里写清）**：iOS 没有"先选一个空目标再往里写"的 API
/// （<c>UIDocumentPicker</c> 的导出模式要求文件已存在）。因此 iOS 的下载流程是：
/// 下载到私有暂存 → <see cref="IosExportPicker"/> 让用户选保存位置 → 系统复制 → 释放暂存。
/// 这就是 <see cref="Security.SftpTransferQueue"/> 里 <c>destination == null</c> +
/// <c>ReadyToExport</c> 分支存在的原因。
/// </para>
/// </summary>
internal static partial class MauiFilePickers
{
    internal static partial async Task<IFileSource?> PickSourceAsync(CancellationToken cancellationToken)
    {
        NSUrl? url = await IosDocumentPicker.PickAsync(cancellationToken).ConfigureAwait(false);
        return url is null ? null : new IosSecurityScopedSource(url);
    }

    /// <summary>iOS 在下载**前**无法给出目标：返回 <c>null</c>，走 <see cref="IosExportPicker"/>。</summary>
    internal static partial Task<IFileDestination?> PickDestinationAsync(string suggestedName,
        CancellationToken cancellationToken) => Task.FromResult<IFileDestination?>(null);

    internal static partial Task<bool> ExportStagedAsync(string stagedPath, string suggestedName,
        CancellationToken cancellationToken) =>
        IosExportPicker.ExportAsync(stagedPath, suggestedName, cancellationToken);
}

/// <summary>
/// iOS 导出：把暂存文件交给系统"存到文件"选择器。
/// <para>
/// 待实测（M-T8-3）：.NET for iOS 上 <c>UIDocumentPickerViewController</c> 的导出构造函数
/// 绑定名在多次版本里变动（<c>forExporting:</c> / <c>UIDocumentPickerMode.ExportToService</c>）。
/// 语义是确定的：传入**已存在**的本地 URL、<c>asCopy = true</c>，用户选择位置后由系统复制，
/// 我们随后删除暂存文件。
/// </para>
/// </summary>
internal static class IosExportPicker
{
    internal static async Task<bool> ExportAsync(string stagedPath, string suggestedName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NSUrl url = NSUrl.FromFilename(stagedPath);
        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        UIDocumentPickerViewController? presented = null;

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            UIViewController root = UIApplication.SharedApplication.KeyWindow?.RootViewController
                ?? throw new InvalidOperationException("没有可用于呈现选择器的根控制器。");

            var picker = new UIDocumentPickerViewController([url], asCopy: true)
            {
                Delegate = new ExportDelegate(completion),
            };
            root.PresentViewController(picker, animated: true, completionHandler: null);
            presented = picker;
        }).ConfigureAwait(false);

        using (cancellationToken.Register(() =>
        {
            if (!completion.TrySetCanceled(cancellationToken)) return;
            UIDocumentPickerViewController? picker = presented;
            if (picker is null) return;
            MainThread.BeginInvokeOnMainThread(() => picker.DismissViewController(animated: true, completionHandler: null));
        }))
            return await completion.Task.ConfigureAwait(false);
    }

    private sealed class ExportDelegate(TaskCompletionSource<bool> completion) : UIDocumentPickerDelegate
    {
        // 导出模式下系统复制成功后回调 DidPickDocument；取消回调 WasCancelled。
        public override void DidPickDocument(UIDocumentPickerViewController controller, NSUrl url) =>
            completion.TrySetResult(true);

        public override void WasCancelled(UIDocumentPickerViewController controller) =>
            completion.TrySetResult(false);
    }
}
