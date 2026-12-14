namespace ApexShell.Mobile.Security;

/// <summary>
/// 一次暂停/恢复判定的输入。全是纯数据，UI 只负责把真实状态填进来，
/// 决策本身可在 <c>net10.0</c> 单测里穷举（不需要 MAUI 生命周期）。
/// </summary>
public readonly record struct MonitorPollingInput(
    bool PanelVisible,
    bool IsActiveTab,
    bool IsForeground,
    bool ScreenOn,
    bool ExecChannelDisabled,
    bool MeteredNetwork,
    bool DataSaver,
    bool AutoRefreshEnabled);

public enum MonitorPollingReason
{
    /// <summary>可以采样。</summary>
    Active,
    /// <summary>监控视图不在屏幕上（被终端/文件面板遮挡，或标签页切走）。</summary>
    PanelHidden,
    /// <summary>该标签不是当前激活标签。</summary>
    InactiveTab,
    /// <summary>App 在后台（<c>OnBackground(true)</c>）。</summary>
    Background,
    /// <summary>屏幕熄灭 / 设备锁屏。</summary>
    ScreenOff,
    /// <summary>Exec Channel 被禁用：永久停表，只显示指引。</summary>
    ExecChannelDisabled,
    /// <summary>用户关掉"自动刷新"：只在手动点刷新时采样。</summary>
    Manual
}

/// <summary>采样决策。<see cref="ShouldPoll"/> 为 false 时 <see cref="Interval"/> 无意义。</summary>
public readonly record struct MonitorPollingDecision(bool ShouldPoll, TimeSpan Interval, MonitorPollingReason Reason)
{
    public string Describe() => Reason switch
    {
        MonitorPollingReason.Active => "自动刷新中",
        MonitorPollingReason.PanelHidden => "已暂停：监控面板不在前台",
        MonitorPollingReason.InactiveTab => "已暂停：非当前标签",
        MonitorPollingReason.Background => "已暂停：App 在后台",
        MonitorPollingReason.ScreenOff => "已暂停：屏幕已关闭",
        MonitorPollingReason.ExecChannelDisabled => MonitorSessionUnavailable.ExecChannelDisabled,
        _ => "手动刷新"
    };
}

/// <summary>
/// 采样节流策略（纯函数）。判定顺序**不可交换**：
/// Exec 禁用 → 后台 → 熄屏 → 面板不可见 → 非激活标签 → 手动 → 采样。
/// <para>
/// 桌面只有"面板可见 + 勾选自动刷新"两条（<c>MonitorPanel.xaml.cs:33-44</c>），
/// 移动端必须额外处理后台、熄屏、多标签（后台标签继续采样 =
/// 每个标签一条 <c>ps -eo</c>，6 个标签就是 6 倍负载 + 6 倍耗电）。
/// </para>
/// </summary>
public static class MonitorPollingPolicy
{
    /// <summary>正常间隔：与桌面 3 秒一致（<c>MonitorPanel.xaml.cs:14</c>）。</summary>
    public static readonly TimeSpan NormalInterval = TimeSpan.FromSeconds(3);

    /// <summary>省流/蜂窝网间隔：8 秒。一次采样固定 3 条命令通道请求（<c>LinuxMonitor.Probe</c>），蜂窝下 3s 太贵。</summary>
    public static readonly TimeSpan ConstrainedInterval = TimeSpan.FromSeconds(8);

    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(30);

    public static MonitorPollingDecision Decide(in MonitorPollingInput input)
    {
        if (input.ExecChannelDisabled)
            return new MonitorPollingDecision(false, Timeout.InfiniteTimeSpan, MonitorPollingReason.ExecChannelDisabled);

        if (!input.IsForeground)
            return new MonitorPollingDecision(false, Timeout.InfiniteTimeSpan, MonitorPollingReason.Background);

        if (!input.ScreenOn)
            return new MonitorPollingDecision(false, Timeout.InfiniteTimeSpan, MonitorPollingReason.ScreenOff);

        if (!input.PanelVisible)
            return new MonitorPollingDecision(false, Timeout.InfiniteTimeSpan, MonitorPollingReason.PanelHidden);

        if (!input.IsActiveTab)
            return new MonitorPollingDecision(false, Timeout.InfiniteTimeSpan, MonitorPollingReason.InactiveTab);

        if (!input.AutoRefreshEnabled)
            return new MonitorPollingDecision(false, Timeout.InfiniteTimeSpan, MonitorPollingReason.Manual);

        TimeSpan interval = input.MeteredNetwork || input.DataSaver ? ConstrainedInterval : NormalInterval;
        return new MonitorPollingDecision(true, Clamp(interval), MonitorPollingReason.Active);
    }

    /// <summary>把任意间隔夹进 1..30 秒（防止配置/平台给出的 0 或极大值）。</summary>
    public static TimeSpan Clamp(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) return MinInterval;
        if (interval < MinInterval) return MinInterval;
        if (interval > MaxInterval) return MaxInterval;
        return interval;
    }
}
