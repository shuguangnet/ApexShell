// src/MobileSecurity/Resilience/SessionReconnectCoordinator.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security.Resilience;

/// <summary>
/// 一次真实的重连尝试。生产实现是 T6 的适配器（§2.10），测试用替身（§3.3）。
/// <para>
/// 实现方**必须**在 <paramref name="cancellationToken"/> 取消时抛 <see cref="OperationCanceledException"/>
/// 或返回失败；协调器会把它归到 <see cref="DisconnectCause.Canceled"/> 并退出循环。
/// </para>
/// </summary>
public interface IReconnectWorker
{
    Task<ReconnectAttempt> TryReconnectAsync(string tabId, CancellationToken cancellationToken);
}

/// <summary>蜂窝/计费网络的联动出口（T10 的生产实现转发到 T9 的 <c>MonitorHost.SetMeteredNetwork</c>）。</summary>
public interface IMeteredNetworkSink
{
    void OnMeteredNetworkChanged(bool metered);
}

/// <summary>
/// 多标签重连协调器。**一个实例管所有标签**（不是每标签一个实例）：
/// 网络恢复时要一次性唤醒所有正在退避的标签，单实例才有全局视野。
/// <para>
/// 线程模型：所有状态在 <c>gate</c> 内；<c>await</c> 全部在锁外；事件全部锁外触发；
/// <b>不创建、不 Dispose 任何 <see cref="CancellationTokenSource"/></b> ——
/// 等待由注入的 <c>delay</c> 与每次新建的 <see cref="TaskCompletionSource{TResult}"/> 完成，
/// 因此不存在"并发释放 CTS 导致 <see cref="ObjectDisposedException"/> / 竞态"这一类问题。
/// </para>
/// </summary>
public sealed class SessionReconnectCoordinator
{
    private sealed class TabState
    {
        internal ReconnectStatus Status = ReconnectStatus.Idle;
        internal int Attempt;
        internal DisconnectCause? Cause;
        internal string? Detail;
        internal TimeSpan? NextRetryIn;
        internal TaskCompletionSource<bool>? Wake;
        internal long LastWakeTick = long.MinValue;
        internal Task? Loop;
    }

    private readonly ReconnectPolicy policy;
    private readonly DisconnectClassifier classifier;
    private readonly IReconnectWorker worker;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<double> random;
    private readonly Func<long> tick;
    private readonly IMeteredNetworkSink? metered;
    private readonly object gate = new();
    private readonly Dictionary<string, TabState> tabs = new(StringComparer.Ordinal);
    private readonly NetworkChangeDetector network = new();

    /// <param name="delay">
    /// 可注入的等待。生产用 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>；
    /// 测试注入"立即完成/手动放行"的替身，从而不依赖真实时间（§3.3）。
    /// </param>
    /// <param name="random">返回 <c>[0,1]</c> 的随机源；测试注入常量。</param>
    /// <param name="tick">单调毫秒时钟（生产 <c>Environment.TickCount64</c>）。</param>
    public SessionReconnectCoordinator(
        IReconnectWorker worker,
        ReconnectPolicy? policy = null,
        DisconnectClassifier? classifier = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<double>? random = null,
        Func<long>? tick = null,
        IMeteredNetworkSink? metered = null)
    {
        this.worker = worker ?? throw new ArgumentNullException(nameof(worker));
        this.policy = policy ?? new ReconnectPolicy();
        this.classifier = classifier ?? new DisconnectClassifier();
        this.delay = delay ?? static (value, token) => Task.Delay(value, token);
        this.random = random ?? static () => Random.Shared.NextDouble();
        this.tick = tick ?? static () => Environment.TickCount64;
        this.metered = metered;
    }

    /// <summary>状态变化（锁外触发）。T6 需自行切主线程。</summary>
    public event Action<ReconnectState>? StateChanged;

    /// <summary>需要用户介入（凭据缺失/指纹变化）。参数：标签、原因、说明。</summary>
    public event Action<string, DisconnectCause, string?>? NeedsUserAction;

    /// <summary>自动重连成功。</summary>
    public event Action<string>? Reconnected;

    public ReconnectPolicy Policy => policy;

    /// <summary>取一个标签的当前状态（无记录 → null）。</summary>
    public ReconnectState? GetState(string tabId)
    {
        if (string.IsNullOrEmpty(tabId)) return null;
        lock (gate) return tabs.TryGetValue(tabId, out TabState? state) ? SnapshotLocked(tabId, state) : null;
    }

    /// <summary>
    /// 报告一次断线。<paramref name="lifetime"/> 由宿主传入（App/标签生命周期），
    /// 协调器只把它传给 worker 与 delay，**不持有、不释放**。
    /// </summary>
    public void Signal(string tabId, Exception? error, DisconnectContext context, CancellationToken lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);

        DisconnectCause cause = classifier.Classify(error, context);

        if (!DisconnectCauses.AllowsAutoRetry(cause))
        {
            bool needsUser;
            lock (gate)
            {
                TabState state = GetOrAdd(tabId);
                if (state.Status == ReconnectStatus.Stopped) return;
                state.Cause = cause;
                state.Detail = error?.Message;
                state.NextRetryIn = null;
                state.Status = DisconnectCauses.RequiresUserAction(cause)
                    ? ReconnectStatus.Blocked
                    : ReconnectStatus.Stopped;
                state.Wake?.TrySetResult(false);
                state.Wake = null;
                state.Loop = null;
                needsUser = state.Status == ReconnectStatus.Blocked;
            }
            Publish(tabId);
            if (needsUser) NeedsUserAction?.Invoke(tabId, cause, error?.Message);
            return;
        }

        lock (gate)
        {
            TabState state = GetOrAdd(tabId);
            if (state.Status == ReconnectStatus.Stopped) return;
            state.Status = ReconnectStatus.Waiting;
            state.Cause = cause;
            state.Detail = error?.Message;
            state.NextRetryIn = null;
            state.Wake?.TrySetResult(false);
            state.Wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Publish(tabId);
        EnsureLoop(tabId, lifetime);
    }

    /// <summary>
    /// 网络状态变化。离线 → 在线时**提前唤醒**所有正在退避的标签（同一标签在
    /// <see cref="ReconnectPolicyOptions.WakeDebounce"/> 内只唤醒一次）；蜂窝切换联动计量出口。
    /// </summary>
    public NetworkTransition ApplyNetwork(NetworkStateSnapshot snapshot)
    {
        NetworkTransition transition;
        List<TaskCompletionSource<bool>> woken = new();
        long now = tick();
        long debounceMs = (long)policy.Options.WakeDebounce.TotalMilliseconds;

        lock (gate)
        {
            transition = network.Apply(snapshot);
            if (transition == NetworkTransition.CameOnline)
            {
                foreach (TabState state in tabs.Values)
                {
                    if (state.Status != ReconnectStatus.Waiting || state.Wake is null) continue;
                    if (state.LastWakeTick != long.MinValue && now - state.LastWakeTick < debounceMs) continue;
                    state.LastWakeTick = now;
                    woken.Add(state.Wake);
                }
            }
        }

        // 锁外唤醒 + 锁外通知外部出口（订阅方可能同步回读本类状态）。
        foreach (TaskCompletionSource<bool> wake in woken) wake.TrySetResult(true);
        metered?.OnMeteredNetworkChanged(snapshot.Online && snapshot.Metered);
        return transition;
    }

    /// <summary>便捷重载（生产由平台网络监听调用）。</summary>
    public void OnNetworkChanged(NetworkStateSnapshot snapshot) => _ = ApplyNetwork(snapshot);

    /// <summary>
    /// 手动"立即重连"：复位次数并跳过剩余退避。用户点按钮/重新输入凭据后调用。
    /// 若循环已退出（<see cref="ReconnectStatus.Blocked"/> / <see cref="ReconnectStatus.Exhausted"/> /
    /// <see cref="ReconnectStatus.Stopped"/>），会重新启动一轮。
    /// </summary>
    public Task TriggerManualAsync(string tabId, CancellationToken lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);

        TaskCompletionSource<bool>? wake;
        lock (gate)
        {
            TabState state = GetOrAdd(tabId);
            state.Attempt = 0;
            state.Status = ReconnectStatus.Waiting;
            state.Cause = null;
            state.Detail = null;
            state.NextRetryIn = null;
            state.LastWakeTick = long.MinValue;
            wake = state.Wake;
            state.Wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Publish(tabId);
        wake?.TrySetResult(true);

        EnsureLoop(tabId, lifetime);

        lock (gate)
            return tabs.TryGetValue(tabId, out TabState? state) && state.Loop is { } loop
                ? loop
                : Task.CompletedTask;
    }

    /// <summary>停止一个标签（用户断开、远端正常结束、标签关闭）。</summary>
    public void Stop(string tabId, DisconnectCause cause = DisconnectCause.UserClosed)
    {
        if (string.IsNullOrEmpty(tabId)) return;
        bool exists;
        lock (gate)
        {
            exists = tabs.TryGetValue(tabId, out TabState? state);
            if (exists && state is not null)
            {
                if (state.Status == ReconnectStatus.Stopped) return;
                state.Status = ReconnectStatus.Stopped;
                state.Cause = cause;
                state.Detail = null;
                state.NextRetryIn = null;
                state.Wake?.TrySetResult(false);
                state.Wake = null;
                state.Loop = null;
            }
        }
        if (exists) Publish(tabId);
    }

    /// <summary>
    /// 回前台时发现"会话其实一直活着"（T5 的 <c>State == Connected</c>）：
    /// 干净地复位为 <see cref="ReconnectStatus.Idle"/>，**不发起重连、不要求凭据**。
    /// <para>
    /// 为什么必须有它（评审阻断项 2）：后台切换期间 SSH 会话常常没有断
    /// （Android 前台服务 + TCP 还活着；iOS 短时后台也一样）。若回前台一律走"凭据判定"，
    /// 未保存密码的标签会被误标成 Blocked 并弹密码框——用户什么都没做却要被要求重新登录。
    /// </para>
    /// <para>本方法也是"后台 Stop 之后误伤活会话"的修复出口：幂等、可在任意状态调用。</para>
    /// </summary>
    public void ResumeConnected(string tabId)
    {
        if (string.IsNullOrEmpty(tabId)) return;
        bool exists;
        lock (gate)
        {
            exists = tabs.TryGetValue(tabId, out TabState? state);
            if (exists && state is not null)
            {
                state.Status = ReconnectStatus.Idle;
                state.Attempt = 0;
                state.Cause = null;
                state.Detail = null;
                state.NextRetryIn = null;
                state.Wake?.TrySetResult(false);
                state.Wake = null;
                state.Loop = null;
            }
        }
        if (exists) Publish(tabId);
    }

    /// <summary>
    /// 进后台：只停**正在自动拨号**的标签（<see cref="ReconnectStatus.Waiting"/> /
    /// <see cref="ReconnectStatus.Connecting"/>）。
    /// <para>
    /// <b>为什么 <see cref="ReconnectStatus.Idle"/> 不动</b>：会话还活着（Android 前台服务 / iOS 短时
    /// 后台），Stop 它只会制造一次假断线（评审阻断项 2）。
    /// </para>
    /// <para>
    /// <b>为什么 <see cref="ReconnectStatus.Blocked"/> / <see cref="ReconnectStatus.Exhausted"/> 也不动</b>：
    /// 这两种状态**本来就不拨号**（循环已退出），保留它们才能让 UI 继续显示"指纹已变化"/"凭据缺失"/
    /// "重试已暂停"；若把它们改成 Stopped，回前台按"凭据可用"判定会重试一次指纹错误的连接，
    /// 等于把"必须人工确认"降级成"自动重试一次"——违反安全红线。
    /// </para>
    /// <para>返回被停掉的标签 id；回前台只处理这些标签（配合 <see cref="ResumeConnected"/>）。</para>
    /// </summary>
    public IReadOnlyList<string> SuspendPendingForBackground()
    {
        List<string> pending = new();
        lock (gate)
        {
            foreach (KeyValuePair<string, TabState> pair in tabs)
            {
                TabState state = pair.Value;
                if (state.Status is not (ReconnectStatus.Waiting or ReconnectStatus.Connecting)) continue;

                state.Status = ReconnectStatus.Stopped;
                state.Cause = DisconnectCause.Canceled;
                state.Detail = null;
                state.NextRetryIn = null;
                state.Wake?.TrySetResult(false);
                state.Wake = null;
                state.Loop = null;
                pending.Add(pair.Key);
            }
        }
        foreach (string tabId in pending) Publish(tabId);
        return pending;
    }

    /// <summary>彻底移除一个标签的状态（标签关闭时调用；不 Dispose 任何对象）。</summary>
    public void Forget(string tabId)
    {
        if (string.IsNullOrEmpty(tabId)) return;
        Stop(tabId, DisconnectCause.UserClosed);
        lock (gate) tabs.Remove(tabId);
    }

    /// <summary>
    /// 单测/诊断用：等待该标签的重连循环结束（没有循环时返回已完成任务）。
    /// 生产不要等它——它可能等到次数用尽。
    /// </summary>
    public Task WhenSettledAsync(string tabId)
    {
        lock (gate)
            return tabs.TryGetValue(tabId, out TabState? state) && state.Loop is { } loop
                ? loop
                : Task.CompletedTask;
    }

    // ── 内部 ──────────────────────────────────────────────────────────────────

    private TabState GetOrAdd(string tabId)
    {
        if (tabs.TryGetValue(tabId, out TabState? existing)) return existing;
        var created = new TabState();
        tabs[tabId] = created;
        return created;
    }

    private ReconnectState SnapshotLocked(string tabId, TabState state) =>
        new(tabId, state.Status, state.Attempt, state.Cause, state.NextRetryIn, state.Detail);

    private void Publish(string tabId)
    {
        ReconnectState? snapshot;
        lock (gate) snapshot = tabs.TryGetValue(tabId, out TabState? state) ? SnapshotLocked(tabId, state) : null;
        if (snapshot is not null) StateChanged?.Invoke(snapshot);
    }

    private void EnsureLoop(string tabId, CancellationToken lifetime)
    {
        lock (gate)
        {
            TabState state = GetOrAdd(tabId);
            if (state.Loop is { IsCompleted: false }) return;
            if (state.Status is ReconnectStatus.Stopped or ReconnectStatus.Blocked or ReconnectStatus.Exhausted) return;
            // Task.Run 在锁内启动是安全的：循环的第一件事就是进 gate（与这里同一把锁），
            // 不会与"状态已确定"的假设交错。
            state.Loop = Task.Run(() => RunLoopAsync(tabId, lifetime), CancellationToken.None);
        }
    }

    private async Task RunLoopAsync(string tabId, CancellationToken lifetime)
    {
        while (!lifetime.IsCancellationRequested)
        {
            TimeSpan wait;
            Task<bool>? wakeTask;

            lock (gate)
            {
                TabState state = GetOrAdd(tabId);
                // Idle 也在退出条件里：ResumeConnected 会把"其实还活着"的标签复位成 Idle，
                // 若循环继续跑下去，它会在下一次等待后发起一次没有意义的重连。
                if (state.Status is ReconnectStatus.Stopped or ReconnectStatus.Blocked or ReconnectStatus.Idle)
                {
                    state.Loop = null;
                    return;
                }

                if (state.Attempt >= policy.Options.MaxAttempts)
                {
                    state.Status = ReconnectStatus.Exhausted;
                    state.NextRetryIn = null;
                    state.Wake?.TrySetResult(false);
                    state.Wake = null;
                    state.Loop = null;
                    wait = TimeSpan.Zero;
                    wakeTask = null;
                }
                else
                {
                    state.Attempt++;
                    ReconnectSchedule schedule = policy.Schedule(state.Attempt, random());
                    state.Status = ReconnectStatus.Waiting;
                    state.NextRetryIn = schedule.Delay;
                    state.Wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    wakeTask = state.Wake.Task;
                    wait = schedule.Delay;
                }
            }

            Publish(tabId);
            if (wakeTask is null) return;   // Exhausted

            await WaitForAsync(wait, wakeTask, lifetime).ConfigureAwait(false);
            if (lifetime.IsCancellationRequested) return;

            ReconnectAttempt result;
            lock (gate)
            {
                TabState state = GetOrAdd(tabId);
                if (state.Status is ReconnectStatus.Stopped or ReconnectStatus.Blocked
                    or ReconnectStatus.Exhausted or ReconnectStatus.Idle)
                {
                    state.Loop = null;
                    return;
                }
                state.Status = ReconnectStatus.Connecting;
                state.NextRetryIn = null;
            }
            Publish(tabId);

            try
            {
                result = await worker.TryReconnectAsync(tabId, lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                result = ReconnectAttempt.Failed(classifier.Classify(error, DisconnectContext.Default), error.Message);
            }

            bool needsUser = false;
            bool finished = false;
            DisconnectCause cause = DisconnectCause.Unknown;
            string? detail = null;
            lock (gate)
            {
                TabState state = GetOrAdd(tabId);
                if (result.Connected)
                {
                    state.Status = ReconnectStatus.Idle;
                    state.Attempt = 0;
                    state.Cause = null;
                    state.Detail = null;
                    state.NextRetryIn = null;
                    state.Loop = null;
                    finished = true;
                }
                else
                {
                    DisconnectCause failure = result.FailureCause ?? DisconnectCause.Unknown;
                    state.Cause = failure;
                    state.Detail = result.Detail;
                    if (result.CredentialRequired || DisconnectCauses.RequiresUserAction(failure))
                    {
                        state.Status = ReconnectStatus.Blocked;
                        state.NextRetryIn = null;
                        state.Loop = null;
                        needsUser = true;
                        cause = failure;
                        detail = result.Detail;
                        finished = true;
                    }
                    else if (!DisconnectCauses.AllowsAutoRetry(failure))
                    {
                        state.Status = ReconnectStatus.Stopped;
                        state.NextRetryIn = null;
                        state.Loop = null;
                        finished = true;
                    }
                }
            }

            Publish(tabId);
            if (result.Connected)
            {
                Reconnected?.Invoke(tabId);
                return;
            }
            if (needsUser) NeedsUserAction?.Invoke(tabId, cause, detail);
            if (finished) return;
            // 仍是 NetworkDrop：继续下一轮（次数在循环顶部递增，超过 MaxAttempts 会进 Exhausted）。
        }
    }

    /// <summary>
    /// 等"退避到期"或"网络恢复唤醒"两者先到。
    /// 落败的 delay 任务必须被观察掉异常（取消时 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>
    /// 会抛 <see cref="TaskCanceledException"/>），否则会变成 UnobservedTaskException。
    /// </summary>
    private async Task WaitForAsync(TimeSpan delayValue, Task<bool> wakeTask, CancellationToken lifetime)
    {
        if (delayValue <= TimeSpan.Zero) return;
        Task delayTask = delay(delayValue, lifetime);
        try
        {
            await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
        }
        finally
        {
            _ = delayTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
