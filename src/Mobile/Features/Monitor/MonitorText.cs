namespace ApexShell.Mobile.Features.Monitor;

/// <summary>
/// 监控面板的格式化与文案。集中在 T9 自己的一个文件里，**不新增 resx**
/// （避免触碰 T2 的本地化资源与 build 流程）；后续 T10 若要接 T6 的本地化目录，
/// 只需把这里的常量换成查表，调用点不变。
/// </summary>
internal static class MonitorText
{
    public const string Title = "系统监控";
    public const string SectionTerminal = "终端";
    public const string SectionFiles = "文件";
    public const string SectionMonitor = "监控";
    public const string Sampling = "采样中…";
    public const string AllCores = "全部逻辑核心";
    public const string SwapDisabled = "未启用";
    public const string SwapUnavailable = "服务器未配置 Swap";
    public const string NoMounts = "未读取到挂载点";
    public const string NoInterfaces = "未读取到网卡";
    public const string FilterPlaceholder = "按进程名称或 PID 筛选";
    public const string Refresh = "刷新";
    public const string Terminate = "结束进程…";
    public const string AutoRefresh = "自动刷新（3 秒）";
    public const string DataSaver = "省流模式（8 秒）";
    public const string Mounts = "挂载点（Mounts）";
    public const string Interfaces = "网卡（Interfaces）";
    public const string ConfirmTitle = "确认结束进程";
    public const string ConfirmAccept = "发送 SIGTERM";
    public const string ConfirmCancel = "取消";

    /// <summary>与桌面 <c>MonitorPanel.Bytes</c>（<c>MonitorPanel.xaml.cs:73-79</c>）同口径。</summary>
    public static string Bytes(double value)
    {
        if (!double.IsFinite(value)) return "—";
        return value switch
        {
            >= 1073741824 => $"{value / 1073741824:0.#} GiB",
            >= 1048576 => $"{value / 1048576:0.#} MiB",
            >= 1024 => $"{value / 1024:0.#} KiB",
            _ => $"{Math.Max(0, value):0} B"
        };
    }

    public static string Percent(double? value) =>
        value is { } number && double.IsFinite(number) ? $"{Math.Clamp(number, 0, 100):0.#}%" : "—";

    /// <summary>运行时间：与桌面不同，桌面不显示 uptime；这是 T9 新增的概要字段（<c>SystemSnapshot.Uptime</c>，<c>LinuxMonitor.cs:8</c>）。</summary>
    public static string Uptime(long seconds)
    {
        if (seconds < 0) return "—";
        long days = seconds / 86400;
        long hours = seconds % 86400 / 3600;
        long minutes = seconds % 3600 / 60;
        if (days > 0) return $"{days} 天 {hours} 小时";
        if (hours > 0) return $"{hours} 小时 {minutes} 分";
        return $"{Math.Max(0, minutes)} 分钟";
    }
}
