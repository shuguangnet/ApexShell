// src/Mobile/Platforms/iOS/IosBackgroundGuard.cs（新增）
#if IOS
using UIKit;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// iOS 后台合规的短时收尾守卫。
/// <para>
/// <b>合规边界（任务书红线）</b>：只使用 <c>BeginBackgroundTask</c>（App 退到后台后系统给的
/// 约 30 秒收尾时间），<b>不</b>声明任何 <c>UIBackgroundModes</c>（audio/location/voip 等）。
/// 伪造后台模式会违反 App Store 审核 2.5.4 与 2.7.10，且与本 App 的功能不相称。
/// </para>
/// <para>
/// <b>预算</b>：系统给的剩余时间不保证（<c>BackgroundTimeRemaining</c> 在模拟器上常是极大值，
/// 真机上通常 ~30s）。T10 取 <b>25s</b> 作为自管上限，留 5s 给 <c>EndBackgroundTask</c> 与
/// 有界队列的收尾；到期先取消，再等一个帧让清理完成。
/// </para>
/// <para>
/// <b>待编译核实（M-T10-2）</b>：<c>BeginBackgroundTask</c> 的返回类型在不同 .NET for iOS 版本里
/// 可能是 <c>nint</c>（<c>UIBackgroundTaskIdentifier</c>）或 <c>nuint</c>。本文件两处都写成
/// <c>var</c>/字段 <c>nint</c>；若编译报类型不匹配，只改字段与 <c>EndBackgroundTask</c> 的实参类型
/// （`UIApplication.BackgroundTaskInvalid` 与之同类型）。
/// </para>
/// </summary>
internal sealed class IosBackgroundGuard : IBackgroundGuard
{
    /// <summary>自管上限（系统 ~30s，留 5s 收尾）。</summary>
    internal const double SafetyBudgetSeconds = 25;

    private readonly object gate = new();
    private readonly Func<long> tick;
    private nint taskId = UIApplication.BackgroundTaskInvalid;
    private CancellationTokenSource? budget;
    private int running;

    internal IosBackgroundGuard(Func<long>? tick = null) => this.tick = tick ?? static () => Environment.TickCount64;

    public bool IsActive { get { lock (gate) return taskId != UIApplication.BackgroundTaskInvalid; } }

    public async Task RunAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        // 同一时刻只允许一个后台收尾（多个标签同时切后台时，第二次调用直接并入第一次的窗口）。
        if (Interlocked.Exchange(ref running, 1) != 0)
        {
            await work(cancellationToken).ConfigureAwait(false);
            return;
        }

        // 刻意不 Dispose 这个 CTS：expirationHandler 可能在与 finally 不同的线程上 Cancel，
        // 对并发使用的 CTS 调 Dispose 正是任务书明令禁止的竞态来源（T10 并发纪律第 3 条）。
        var localBudget = new CancellationTokenSource();
        nint id = UIApplication.BackgroundTaskInvalid;

        try
        {
            id = UIApplication.SharedApplication.BeginBackgroundTask("ApexShell.Transfer", () =>
            {
                try { localBudget.Cancel(); }
                catch (ObjectDisposedException) { /* 不会发生（从不 Dispose），保留防御 */ }
            });

            lock (gate) { taskId = id; budget = localBudget; }

            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, localBudget.Token);

            Task workTask = work(linked.Token);
            Task finished = await Task.WhenAny(
                workTask,
                Task.Delay(TimeSpan.FromSeconds(SafetyBudgetSeconds), CancellationToken.None)).ConfigureAwait(false);

            if (!ReferenceEquals(finished, workTask))
            {
                // 超时：先取消，再**不等**它（可能卡在不响应取消的 I/O 上），观察异常后返回。
                localBudget.Cancel();
                _ = workTask.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return;
            }

            await workTask.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
            lock (gate)
            {
                if (ReferenceEquals(budget, localBudget)) budget = null;
                taskId = UIApplication.BackgroundTaskInvalid;
            }
            if (id != UIApplication.BackgroundTaskInvalid)
            {
                try { UIApplication.SharedApplication.EndBackgroundTask(id); }
                catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { }
            }
        }
    }
}
#endif
