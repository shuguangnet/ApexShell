using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>一次 Tick 的结果（供 UI 状态条与单测断言）。</summary>
public enum MonitorEngineOutcome
{
    /// <summary>成功采到新帧。</summary>
    Sampled,
    /// <summary>未到间隔 / 已有在途请求（单飞）。</summary>
    Throttled,
    /// <summary>策略要求暂停，且已取消在途请求。</summary>
    Paused,
    /// <summary>Exec Channel 被禁用，永久停表（不会反复刷错）。</summary>
    Blocked,
    /// <summary>本次采样失败（网络/解析/远端命令非零退出），下一轮重试。</summary>
    Failed,
    /// <summary>样本时间戳没有前进（<c>next.Sampled &lt;= previous.Sampled</c>），整帧丢弃（桌面 <c>MonitorPanel.xaml.cs:102</c>）。</summary>
    Stale
}

public sealed class MonitorEngineOptions
{
    public int Capacity { get; init; } = MonitorHistoryRing.DefaultCapacity;

    /// <summary>UTC 时钟，单测注入以消除 <see cref="Task.Delay"/> 依赖。</summary>
    public Func<DateTime> Clock { get; init; } = static () => DateTime.UtcNow;

    /// <summary>缓存样本（<c>LastSystemSample</c>）被认为"仍新鲜"的最长年龄。</summary>
    public TimeSpan CachedSampleFreshness { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// 每个标签一个采样引擎。职责只有四件：
/// <list type="number">
/// <item>按 <see cref="MonitorPollingPolicy"/> 决定"这一轮要不要采"；</item>
/// <item>**单飞**：同一时刻最多一个 <c>ReadSystemAsync</c>（Core 也复用，但 UI 侧不能靠它）；</item>
/// <item>差值计算（<see cref="MonitorMetrics"/>）→ 写环形缓冲 → 触发事件；</item>
/// <item>暂停时**取消在途请求**；Exec 禁用时永久停表并只抛一次事件。</item>
/// </list>
/// <para>
/// 线程安全约定：状态全部在 <c>gate</c> 内；<c>history.Append</c> 与
/// <c>Updated/Blocked/Failed</c> 事件**全部在锁外**执行（避免回调里再进锁造成死锁，
/// 与 T8 §5.1 的 "锁内不 await、不 Invoke" 同一纪律）。
/// </para>
/// <para>
/// **不持有 <see cref="SemaphoreSlim"/>**：单飞用 <c>bool inFlight</c> + 锁，因此不存在
/// "并发 Dispose 一个可能仍在 WaitAsync 的 SemaphoreSlim" 这类 T5/T8 已经踩过的问题。
/// </para>
/// </summary>
public sealed class MonitorEngine : IDisposable
{
    private readonly object gate = new();
    private readonly IMonitorSession session;
    private readonly MonitorHistoryRing history;
    private readonly Func<DateTime> clock;
    private readonly TimeSpan cachedFreshness;

    private SystemSnapshot? previous;
    private MonitorFrame? lastFrame;
    private DateTime lastAttempt = DateTime.MinValue;
    private bool inFlight;
    private bool execDisabled;
    private bool paused = true;
    private string? lastError;
    private MonitorPollingReason reason = MonitorPollingReason.PanelHidden;
    private CancellationTokenSource? inFlightCancellation;
    private bool disposed;

    public MonitorEngine(IMonitorSession session, MonitorEngineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.session = session;
        MonitorEngineOptions settings = options ?? new MonitorEngineOptions();
        history = new MonitorHistoryRing(settings.Capacity);
        clock = settings.Clock;
        cachedFreshness = settings.CachedSampleFreshness;
        execDisabled = !session.SupportsMonitor;
    }

    /// <summary>本标签的趋势缓冲（UI 直接读，环形缓冲自身线程安全）。</summary>
    public MonitorHistoryRing History => history;

    /// <summary>最近一帧；尚无成功采样时为 null。</summary>
    public MonitorFrame? LastFrame
    {
        get { lock (gate) return lastFrame; }
    }

    public bool IsExecDisabled
    {
        get { lock (gate) return execDisabled; }
    }

    public bool IsPaused
    {
        get { lock (gate) return paused; }
    }

    public MonitorPollingReason Reason
    {
        get { lock (gate) return reason; }
    }

    public string? LastError
    {
        get { lock (gate) return lastError; }
    }

    /// <summary>成功采到一帧后触发。**在采样线程上触发**，UI 必须自己切主线程。</summary>
    public event Action<MonitorFrame>? Updated;

    /// <summary>Exec Channel 被禁用时触发一次（带指引文案）。</summary>
    public event Action<string>? Blocked;

    /// <summary>采样失败时触发（每轮一次，含 <see cref="Exception.Message"/>）。</summary>
    public event Action<string>? Failed;

    /// <summary>
    /// 一轮采样。**先判定策略，再决定是否取消在途请求**——这是"切走标签立即停表"的唯一入口。
    /// </summary>
    public async Task<MonitorEngineOutcome> TickAsync(MonitorPollingInput input, CancellationToken cancellationToken)
    {
        MonitorPollingDecision decision = MonitorPollingPolicy.Decide(input);
        bool shouldPoll = decision.ShouldPoll;

        lock (gate)
        {
            if (disposed) return MonitorEngineOutcome.Failed;
            reason = decision.Reason;

            if (execDisabled)
            {
                paused = true;
                return MonitorEngineOutcome.Blocked;
            }

            if (!shouldPoll)
            {
                // 只改状态；Cancel 必须在锁外（取消回调会同步跑到别的线程的续体）。
                paused = true;
            }
            else
            {
                paused = false;
                if (inFlight) return MonitorEngineOutcome.Throttled;

                DateTime now = clock();
                if (lastAttempt != DateTime.MinValue && now - lastAttempt < decision.Interval)
                    return MonitorEngineOutcome.Throttled;

                inFlight = true;
                lastAttempt = now;
            }
        }

        if (!shouldPoll)
        {
            Pause();
            return MonitorEngineOutcome.Paused;
        }

        return await SampleAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 手动刷新：跳过间隔门控，但仍遵守单飞与 Exec 禁用。
    /// 用户点"刷新"时不应被"距上次 0.4 秒"挡住。
    /// </summary>
    public async Task<MonitorEngineOutcome> RefreshOnceAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (disposed) return MonitorEngineOutcome.Failed;
            if (execDisabled)
            {
                paused = true;
                return MonitorEngineOutcome.Blocked;
            }
            if (inFlight) return MonitorEngineOutcome.Throttled;

            inFlight = true;
            lastAttempt = clock();
        }

        return await SampleAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 停表并取消在途请求。切标签 / 切后台 / 熄屏 / 面板关闭都必须调它。
    /// <para>
    /// 只取消、不 Dispose：CTS 由 <see cref="SampleAsync"/> 的 <c>finally</c> 释放，
    /// 避免"取消方已经 Dispose、等待方还在注册回调"的竞态（与 T5/T8 的
    /// "不要并发 Dispose 同步原语" 同一条纪律）。
    /// </para>
    /// </summary>
    public void Pause()
    {
        CancellationTokenSource? pending;
        lock (gate)
        {
            paused = true;
            pending = inFlightCancellation;
            inFlightCancellation = null;
        }

        if (pending is null) return;
        try { pending.Cancel(); }
        catch (ObjectDisposedException) { /* 已由 SampleAsync 的 finally 释放 */ }
        catch (AggregateException) { /* 回调里的异常不能打断停表 */ }
    }

    /// <summary>
    /// 用 <c>TerminalSession.LastSystemSample</c>（<c>SshTransport.cs:234</c>）做"首帧种子"：
    /// 记住它作为下一次差值的基准，并返回一帧只含内存/磁盘/负载的显示数据（CPU/速率仍为 null）。
    /// <para>
    /// 与桌面 <c>MonitorPanel.xaml.cs:38-42</c> 等价：缓存"比一个 interval 新"时直接显示，
    /// 不立即重读；但移动端还要防"缓存是 10 分钟前的"（切后台很久后回来），
    /// 因此加了 <paramref name="freshness"/> 上限。
    /// </para>
    /// </summary>
    public MonitorFrame? SeedFromCache(TimeSpan? freshness = null)
    {
        SystemSnapshot? cached = session.LastSystemSample;
        if (cached is null) return null;

        TimeSpan limit = freshness ?? cachedFreshness;
        DateTime now = clock();
        if (cached.Sampled > now) return null;                 // 时钟倒流：不信任
        if (now - cached.Sampled > limit) return null;         // 太旧：等真实采样

        lock (gate)
        {
            if (disposed) return null;
            previous = cached;
            // 不写 lastFrame：这一帧没有 CPU/速率，UI 只看内存/磁盘，下一帧才出曲线。
            return MonitorMetrics.Build(null, cached);
        }
    }

    private async Task<MonitorEngineOutcome> SampleAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (gate)
        {
            if (disposed)
            {
                inFlight = false;
                linked.Dispose();
                return MonitorEngineOutcome.Failed;
            }
            inFlightCancellation = linked;
        }

        try
        {
            SystemSnapshot snapshot = await session.ReadSystemAsync(linked.Token).ConfigureAwait(false);
            return Apply(snapshot);
        }
        catch (OperationCanceledException)
        {
            return MonitorEngineOutcome.Paused;
        }
        catch (ObjectDisposedException)
        {
            // 会话已被终端通道释放：不是 Exec 问题，静默停表（必须先于 InvalidOperationException 捕获）。
            return MonitorEngineOutcome.Paused;
        }
        catch (InvalidOperationException)
        {
            // 唯一来源是 SshTransport.cs:373 的 "此连接已关闭 Exec Channel。"。
            MarkExecDisabled();
            return MonitorEngineOutcome.Blocked;
        }
        catch (Exception error)
        {
            Note(error);
            return MonitorEngineOutcome.Failed;
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(inFlightCancellation, linked)) inFlightCancellation = null;
                inFlight = false;
            }
            linked.Dispose();
        }
    }

    private MonitorEngineOutcome Apply(SystemSnapshot snapshot)
    {
        MonitorFrame frame;
        lock (gate)
        {
            if (disposed) return MonitorEngineOutcome.Paused;

            // 与桌面 MonitorPanel.xaml.cs:102 完全一致：采样时间不前进 = 丢弃整帧。
            if (previous is not null && snapshot.Sampled <= previous.Sampled)
                return MonitorEngineOutcome.Stale;

            frame = MonitorMetrics.Build(previous, snapshot);
            previous = snapshot;
            lastFrame = frame;
            lastError = null;
        }

        // 锁外：环形缓冲自带锁，事件可能重入 UI。
        history.Append(MonitorMetrics.Point(frame));
        Updated?.Invoke(frame);
        return MonitorEngineOutcome.Sampled;
    }

    private void MarkExecDisabled()
    {
        bool raise;
        lock (gate)
        {
            raise = !execDisabled;
            execDisabled = true;
            paused = true;
            reason = MonitorPollingReason.ExecChannelDisabled;
        }

        if (raise) Blocked?.Invoke(MonitorSessionUnavailable.ExecChannelDisabled);
    }

    private void Note(Exception error)
    {
        string message = string.IsNullOrWhiteSpace(error.Message)
            ? MonitorSessionUnavailable.ParseFailed
            : error.Message;
        lock (gate) lastError = message;
        Failed?.Invoke(message);
    }

    public void Dispose()
    {
        CancellationTokenSource? pending;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pending = inFlightCancellation;
            inFlightCancellation = null;
        }

        // 先摘事件再取消：取消可能让 SampleAsync 立刻回到 catch 并触发事件。
        Updated = null;
        Blocked = null;
        Failed = null;

        if (pending is null) return;
        try { pending.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }
}
