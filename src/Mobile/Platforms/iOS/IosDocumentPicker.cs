// src/Mobile/Platforms/iOS/IosDocumentPicker.cs（新增，逻辑示意；每个 API 均标待实测）
using Foundation;
using Microsoft.Maui.ApplicationModel;
using UIKit;
using UniformTypeIdentifiers;

namespace ApexShell.Mobile.Platform.Storage;

/// <summary>
/// iOS 文件选择。webkit/uniform type 的绑定名在 .NET for iOS 上多次变动，
/// 因此每个平台调用点都标注了待实测编号（§6.6），但**契约语义是确定的**：
/// <list type="bullet">
/// <item>选择：<c>UIDocumentPickerViewController</c> 以 asCopy = false 打开（拿到原位置 URL）。</item>
/// <item>读写前必须 <c>StartAccessingSecurityScopedResource()</c>，作用域由
///       <see cref="IosSecurityScopeStream"/> 在流关闭时成对 Stop（不是在这里 Stop）。</item>
/// <item>工作区根在启动时打 <c>NSURLIsExcludedFromBackupKey</c>（§2.5）。</item>
/// </list>
/// <para>
/// 刻意做成 <c>static</c> 且**每次调用新建一个 <c>TaskCompletionSource</c>**：
/// 若把 TCS 写成实例字段，第二次调用会立刻返回上一次的结果，而且旧 delegate 仍持有
/// 已完成的 TCS，取消注册也会挂到错误的实例上。
/// </para>
/// </summary>
internal static class IosDocumentPicker
{
    /// <summary>
    /// 呈现系统选择器并等待用户选择。<c>null</c> = 用户取消（不是错误）。
    /// </summary>
    internal static async Task<NSUrl?> PickAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<NSUrl?>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIDocumentPickerViewController? presented = null;

        // PresentViewController 必须在主线程；调用方可能来自后台线程（例如传输队列）。
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            var controller = UIApplication.SharedApplication.KeyWindow?.RootViewController
                ?? throw new InvalidOperationException("没有可用于呈现选择器的根控制器。");

            // 待实测 M9：UTType.Item 的可用性，以及构造函数是 (UTType[], bool) 还是 (string[], mode)。
            var picker = new UIDocumentPickerViewController(new[] { UTType.Item }, asCopy: false)
            {
                AllowsMultipleSelection = false,
                Delegate = new PickerDelegate(completion)
            };
            controller.PresentViewController(picker, animated: true, completionHandler: null);
            presented = picker;
        }).ConfigureAwait(false);

        // 注册要在「控制器已经呈现」之后：若呈现本身抛异常，上面的 await 会直接抛出，
        // 不会留下一个永远不会结束的 TCS 与多余注册。
        using (cancellationToken.Register(() =>
        {
            // 取消必须做两件事：结束等待 + 收掉已经呈现的模态控制器。
            // 只结束 TCS 会把一个永远等不到结果的 picker 留在屏幕上（用户再点会叠一层）。
            if (!completion.TrySetCanceled(cancellationToken)) return;
            var picker = presented;
            if (picker is null) return;
            MainThread.BeginInvokeOnMainThread(
                () => picker.DismissViewController(animated: true, completionHandler: null));
        }))
            return await completion.Task.ConfigureAwait(false);
    }

    private sealed class PickerDelegate(TaskCompletionSource<NSUrl?> completion) : UIDocumentPickerDelegate
    {
        // 待实测 M9：.NET for iOS 的绑定可能是 DidPickDocument(NSUrl) 或 DidPickDocument(NSUrl[])。
        public override void DidPickDocument(UIDocumentPickerViewController controller, NSUrl url) =>
            completion.TrySetResult(url);

        public override void WasCancelled(UIDocumentPickerViewController controller) =>
            completion.TrySetResult(null);
    }
}

/// <summary>
/// 作用域流：打开时 Start，Dispose 时 Stop。**恰好一次**（用 Interlocked 守卫），
/// 避免异常路径里双重 Stop（iOS 上双重释放会破坏作用域计数，导致后续文件访问被拒）。
/// </summary>
internal sealed class IosSecurityScopeStream : Stream
{
    private readonly Foundation.NSUrl url;
    private readonly Stream inner;
    private readonly bool scoped;
    private int disposed;

    internal IosSecurityScopeStream(Foundation.NSUrl url)
    {
        this.url = url;
        scoped = url.StartAccessingSecurityScopedResource();
        try { inner = File.OpenRead(url.Path!); }
        catch { if (scoped) url.StopAccessingSecurityScopedResource(); throw; }
    }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            if (disposing) inner.Dispose();
            if (scoped) url.StopAccessingSecurityScopedResource();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// 把 security-scoped URL 包成 <see cref="IFileSource"/>。
/// **关键点**：`StartAccessingSecurityScopedResource` 与 `Stop…` 必须成对，
/// 且 Stop 只能在流**关闭之后**发生——因此这里返回的是「带作用域生命周期的包装流」，
/// 而不是「打开时 Start、方法返回后 Stop」（后者会让调用方拿到一个已失效的流）。
/// </summary>
internal sealed class IosSecurityScopedSource(Foundation.NSUrl url) : IFileSource
{
    public string DisplayName => url.LastPathComponent ?? "file";

    public long? Length
    {
        get
        {
            if (!url.IsFileUrl) return null;
            try { return (long?)new Foundation.NSFileManager().GetAttributes(url.Path!).Size; }
            catch (Foundation.NSErrorException) { return null; }
            catch (InvalidOperationException) { return null; }
        }
    }

    // 待实测 M9：确认 NSUrl.Path 在 security-scoped URL 上始终非 null。
    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<Stream>(new IosSecurityScopeStream(url));
    }
}
