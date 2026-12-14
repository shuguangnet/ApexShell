// src/MobileSecurity/Terminal/TerminalResizeCoordinator.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// cols/rows 防抖。页面侧只有 rAF 合并（<c>terminal.js:200-210</c>），没有时间防抖；
/// 键盘弹出/旋转会产生 20+ 次 <c>resize</c>，每次都发 PTY 会让 vim/top 反复重排。
/// <para>
/// 算法：<see cref="Offer"/> 只记录"最新一次合法上报"并递增版本号；<see cref="SettleAsync"/>
/// 等待一个静默期，若期间版本号又变就继续等，直到拿到"安静下来后的最后值"。
/// 这样最终值**精确等于**页面最后一次 fit 的结果，且中间值一个都不发给 PTY。
/// </para>
/// <para>
/// <c>delay</c> 可注入，测试里用可控 TCS 替代真实计时器（不 sleep、不 flaky）。
/// </para>
/// </summary>
public sealed class TerminalResizeCoordinator
{
    private readonly TimeSpan quiet;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly SemaphoreSlim signal = new(0);
    private readonly object gate = new();
    private TerminalSize pending = TerminalSize.Default;
    private long stamp;
    private int offers;
    private int rejected;

    public TerminalResizeCoordinator(TimeSpan? quiet = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.quiet = quiet ?? TimeSpan.FromMilliseconds(150);
        if (this.quiet < TimeSpan.Zero || this.quiet > TimeSpan.FromSeconds(2))
            throw new ArgumentOutOfRangeException(nameof(quiet), this.quiet, "静默期必须在 0 到 2 秒之间。");
        this.delay = delay ?? static (time, token) => Task.Delay(time, token);
    }

    public TimeSpan QuietPeriod => quiet;
    public int Offers { get { lock (gate) return offers; } }
    public int Rejected { get { lock (gate) return rejected; } }

    /// <summary>最近一次合法上报（连接前用它作为初始 PTY 尺寸）。</summary>
    public TerminalSize Latest { get { lock (gate) return pending; } }

    /// <summary>
    /// 接收一次上报。非法行列（cols/rows &lt; 2）返回 false 且计入 <see cref="Rejected"/>，
    /// 不改变 <see cref="Latest"/>，也不唤醒等待者。
    /// </summary>
    public bool Offer(uint columns, uint rows, uint width, uint height, out TerminalSize accepted)
    {
        lock (gate)
        {
            if (!TerminalSizeGuard.TryClamp(columns, rows, width, height, out accepted))
            {
                rejected++;
                return false;
            }
            offers++;
            pending = accepted;
            stamp++;
            if (signal.CurrentCount == 0) signal.Release();
        }
        return true;
    }

    /// <summary>
    /// 等待静默期后返回"需要应用到 PTY 的尺寸"。返回 null 表示与 <paramref name="applied"/> 相同，
    /// 调用方无需发 <c>Resize</c>。
    /// </summary>
    public async Task<TerminalSize?> SettleAsync(TerminalSize applied, CancellationToken token)
    {
        while (true)
        {
            long seen;
            lock (gate)
            {
                seen = stamp;
                if (pending == applied) return null;
            }
            await delay(quiet, token).ConfigureAwait(false);
            lock (gate)
            {
                if (stamp == seen) return pending == applied ? null : pending;
            }
        }
    }

    /// <summary>阻塞直到有新上报（供控制器的 resize 循环使用）。</summary>
    public Task WaitForChangeAsync(CancellationToken token) => signal.WaitAsync(token);
}
