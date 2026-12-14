// src/MobileSecurity/Resilience/LifecyclePlanner.cs（新增）
namespace ApexShell.Mobile.Security.Resilience;

/// <summary>
/// 进后台要做的事。**纯数据**：由 <see cref="LifecyclePlanner"/> 计算，由
/// <see cref="AppLifecycleCoordinator"/> 执行。分支只有"有没有可用的前台服务保活"这一条。
/// </summary>
public readonly record struct BackgroundPlan(
    bool StopMonitor,
    bool SuspendTerminals,
    bool KeepTransfers,
    bool AbortTransfers,
    bool FlushTransfers,
    bool ClearInMemoryCredentials,
    bool SuspendReconnect);

/// <summary>回前台要做的事。</summary>
public readonly record struct ForegroundPlan(
    bool ResumeMonitor,
    bool ResumeTerminals,
    bool ReconnectBackgroundTabs);

/// <summary>
/// 生命周期计划（纯函数）。这一段单独成文件的原因：任务书要求"有/无
/// <c>ITransferKeepAlive</c> 两种分支"必须可测，而 MAUI 层不可单测。
/// </summary>
public static class LifecyclePlanner
{
    /// <summary>
    /// 进后台。<paramref name="keepAliveSupported"/> 来自
    /// <c>ITransferKeepAlive.Supported</c>（T8 §2.7.2）；<paramref name="transferring"/> 来自
    /// <c>SftpTerminalFilesHost.PendingTransferCount &gt; 0</c>（§4.4 新增）。
    /// <para>
    /// 三条规则：
    /// <list type="number">
    /// <item>Android 有前台服务且确有传输：<b>保持</b>传输（<c>KeepTransfers=true</c>），不中止、不刷盘；</item>
    /// <item>iOS/无保活且确有传输：<b>中止</b>并<b>在短时窗口内刷盘清理</b>（<c>FlushTransfers=true</c>）；</item>
    /// <item>无论哪条：停监控、停终端推流、清会话级明文、暂停自动重连（后台不反复拨号）。</item>
    /// </list>
    /// </para>
    /// </summary>
    public static BackgroundPlan PlanBackground(bool keepAliveSupported, bool transferring)
    {
        bool keep = keepAliveSupported && transferring;
        return new BackgroundPlan(
            StopMonitor: true,
            SuspendTerminals: true,
            KeepTransfers: keep,
            AbortTransfers: !keep && transferring,
            FlushTransfers: !keepAliveSupported && transferring,
            ClearInMemoryCredentials: true,
            SuspendReconnect: true);
    }

    /// <summary>
    /// 回前台。<paramref name="credentialAvailable"/> 是"至少一个标签能用
    /// <c>ISshCredentials.Read</c> 拿到 secret"（T3 §2.7 每次解密，不缓存）。
    /// 没有可用凭据时**不**自动重连，而是把每个标签标成"需要重新输入"，避免后台循环拨号。
    /// </summary>
    public static ForegroundPlan PlanForeground(bool credentialAvailable) =>
        new(ResumeMonitor: true, ResumeTerminals: true, ReconnectBackgroundTabs: credentialAvailable);
}

/// <summary>回前台时对**单个标签**要做的事。</summary>
public enum ForegroundTabAction
{
    /// <summary>不该动它：这个标签在进后台时并没有待恢复的重连（例如本来就 Idle）。</summary>
    LeaveAlone = 0,

    /// <summary>会话其实一直活着（T5 的 <c>State == Connected</c>）→ 复位为 Idle，不重连、不要凭据。</summary>
    MarkIdle = 1,

    /// <summary>确实断过且凭据可用 → 立即重连（不计入自动次数）。</summary>
    Reconnect = 2,

    /// <summary>确实断过且没有可用凭据 → 标成 Blocked，让 UI 要一次密码。</summary>
    RequireCredentials = 3,
}

/// <summary>
/// 回前台的单标签决策（纯函数，可在 <c>net10.0</c> 单测里跑，评审阻断项 2 的核心）。
/// <para>
/// <b>判定顺序不可交换</b>：
/// <list type="number">
/// <item><paramref name="connected"/> 优先 —— 活会话永远不弹密码、不重连（<c>MarkIdle</c>）；</item>
/// <item>进后台时没有挂起过重连（<paramref name="suspendedForReconnect"/> 为 false）→ 什么都不做；</item>
/// <item>确实断过：按凭据可用性 <c>Reconnect</c> 或 <c>RequireCredentials</c>。</item>
/// </list>
/// </para>
/// <para>
/// 之所以把 <paramref name="connected"/> 放第一：后台期间 Android 的前台服务与 TCP 常常让会话
/// 保持 <c>Connected</c>；把它误判成"需要凭据"就是一次无端的重新登录（更糟：用户没有密码可输，
/// 因为密码本来就在内存里、只是被切后台清掉了 —— 但那不影响已经建立的 SSH 连接）。
/// </para>
/// </summary>
public static class ForegroundTabPolicy
{
    public static ForegroundTabAction Decide(bool connected, bool suspendedForReconnect, bool credentialAvailable)
    {
        if (connected) return ForegroundTabAction.MarkIdle;
        if (!suspendedForReconnect) return ForegroundTabAction.LeaveAlone;
        return credentialAvailable ? ForegroundTabAction.Reconnect : ForegroundTabAction.RequireCredentials;
    }
}
