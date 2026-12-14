// src/Mobile/Platforms/Android/AndroidActivityResultRelay.cs（新增）
using Android.App;
using Android.Content;

namespace ApexShell.Mobile.Platform.Storage;

/// <summary>
/// Activity result 的唯一桥。Android 的 for-result 回调只能由 Activity 接收，
/// 因此需要 <c>MainActivity</c> 覆写 <c>OnActivityResult</c> 并转给这里。
/// <para>
/// 这是 T3 唯一需要对 T2 骨架文件做「受控增补」的地方（T2 的 MainActivity 目前只有 4 行属性）。
/// 它**不是**对仓库既有文件的修改：`src/Mobile/` 尚未落地，属于 T2 交付物，T3 与其同批写入。
/// </para>
/// </summary>
internal static class AndroidActivityResultRelay
{
    internal const int OpenDocumentRequest = 4101;
    internal const int CreateDocumentRequest = 4102;

    /// <summary>
    /// 正在等待的请求。**必须用 Interlocked 成对读写**：取消回调与 OnActivityResult 可能
    /// 在不同线程上竞争同一个槽位。
    /// </summary>
    private static TaskCompletionSource<Intent?>? pending;

    /// <summary>仅供 OnActivityResult 过滤请求码；只在 UI 线程读写，无需 Interlocked。</summary>
    private static int pendingRequest;

    /// <summary>
    /// 启动一次 for-result 选择。**必须在 UI 线程调用**（<c>StartActivityForResult</c> 的约束）。
    /// <para>
    /// 三条退出路径都必须把静态槽位还回去，否则一次取消/一次异常就会让后续所有调用
    /// 永久撞上「已有一个文件选择器在进行中」：
    /// ① 正常返回 → <see cref="OnActivityResult"/> 用 <c>Interlocked.Exchange</c> 清零；
    /// ② 取消 → 注册的回调先 <c>CompareExchange(…, null, …)</c> 再 <c>TrySetCanceled</c>；
    /// ③ <c>StartActivityForResult</c> 同步抛异常 → catch 里同样 CompareExchange 清零。
    /// <c>finally</c> 再做一次幂等兜底（CompareExchange 只在槽位仍是我们时才生效）。
    /// </para>
    /// </summary>
    internal static async Task<Intent?> StartAsync(Activity activity, Intent intent, int requestCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(intent);
        cancellationToken.ThrowIfCancellationRequested();

        // RunContinuationsAsynchronously：避免在 OnActivityResult（UI 线程）里同步跑完
        // 调用方的后续代码，把 UI 线程卡在文件 IO 上。
        var completion = new TaskCompletionSource<Intent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref pending, completion, null) is not null)
            throw new InvalidOperationException("已有一个文件选择器在进行中。");

        pendingRequest = requestCode;

        CancellationTokenRegistration registration = default;
        if (cancellationToken.CanBeCanceled)
        {
            registration = cancellationToken.Register(() =>
            {
                // 先抢回槽位，再结束 TCS：顺序反了会让「已取消但槽位仍占用」成为可能。
                if (Interlocked.CompareExchange(ref pending, null, completion) == completion)
                    completion.TrySetCanceled(cancellationToken);
            });
        }

        try
        {
            // 待实测 M11：Activity 已销毁 / 无匹配 Activity 时这里会抛。
            activity.StartActivityForResult(intent, requestCode);
            return await completion.Task.ConfigureAwait(false);
        }
        catch
        {
            if (Interlocked.CompareExchange(ref pending, null, completion) == completion)
                completion.TrySetCanceled();
            throw;
        }
        finally
        {
            // 先 Dispose 注册：否则取消后回调仍持有 completion，直到 Token 源被回收。
            registration.Dispose();
            Interlocked.CompareExchange(ref pending, null, completion);
        }
    }

    /// <summary>由 <c>MainActivity.OnActivityResult</c> 调用。</summary>
    internal static void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != pendingRequest) return;
        var completion = Interlocked.Exchange(ref pending, null);
        completion?.TrySetResult(resultCode == Result.Ok ? data : null);
    }
}
