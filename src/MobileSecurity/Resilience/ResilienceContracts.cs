// src/MobileSecurity/Resilience/ResilienceContracts.cs（新增）
namespace ApexShell.Mobile.Security.Resilience;

/// <summary>
/// 断线原因。分类原则：<b>宁可少重连，不可错重连</b>。
/// <para>
/// 只有 <see cref="NetworkDrop"/> 允许自动退避重连。其余原因要么必须人工确认
/// （<see cref="HostKeyMismatch"/>）、要么重试一定失败（<see cref="AuthOrCredentialMissing"/>）、
/// 要么语义上就不该重连（<see cref="UserClosed"/> / <see cref="Canceled"/> /
/// <see cref="SessionEnded"/>）。
/// </para>
/// </summary>
public enum DisconnectCause
{
    /// <summary>弱网 / 切网 / 服务器暂时不可达：唯一允许自动退避重连的原因。</summary>
    NetworkDrop = 0,

    /// <summary>
    /// 认证失败，或内存里已没有可用凭据（用户没勾"记住密码"、锁屏/切后台后会话级明文已释放）。
    /// 盲目重试只会连续触发服务器侧的认证失败计数（可能导致封禁），必须停下来问用户。
    /// </summary>
    AuthOrCredentialMissing = 1,

    /// <summary>
    /// 主机指纹变化（Core 的 <c>HostPinException</c>，<c>HostPins.cs:12-20</c>）。
    /// <b>严禁自动重连</b>：自动重连等于把"指纹变化"变成一次静默重试，中间人攻击只需让第一次重连失败。
    /// </summary>
    HostKeyMismatch = 2,

    /// <summary>用户主动断开 / 关闭标签（T6 的"断开"按钮）。</summary>
    UserClosed = 3,

    /// <summary>本次连接被取消（页面销毁、标签切换、App 退出导致的 token 取消）。</summary>
    Canceled = 4,

    /// <summary>
    /// 远端 shell 正常结束（用户输入 <c>exit</c>、服务器正常注销）。
    /// <c>TerminalSession.ReadAsync</c> 读到 0 字节就 break（<c>SshTransport.cs:334</c>），
    /// 它与网络断开在异常层面无法区分——但自动重连会让 <c>exit</c> 变成"关不掉的会话"。
    /// </summary>
    SessionEnded = 5,

    /// <summary>无法归类的异常。保守处理：不自动重连，但保留手动重连入口。</summary>
    Unknown = 6,
}

internal static class DisconnectCauses
{
    internal static bool AllowsAutoRetry(DisconnectCause cause) => cause == DisconnectCause.NetworkDrop;

    internal static bool RequiresUserAction(DisconnectCause cause) =>
        cause is DisconnectCause.AuthOrCredentialMissing or DisconnectCause.HostKeyMismatch;

    internal static string Describe(DisconnectCause cause) => cause switch
    {
        DisconnectCause.NetworkDrop => "网络中断，等待网络恢复后重连。",
        DisconnectCause.AuthOrCredentialMissing => "登录凭据已不可用，请重新输入密码或确认密钥。",
        DisconnectCause.HostKeyMismatch => "主机指纹已变化，连接已停止。请核对指纹后再决定是否重连。",
        DisconnectCause.UserClosed => "连接已断开。",
        DisconnectCause.Canceled => "连接已取消。",
        DisconnectCause.SessionEnded => "SSH 会话已结束。",
        _ => "SSH 连接中断。",
    };
}

/// <summary>
/// 断线时除异常之外的上下文。全部由调用方（T6 的适配器）提供；本层不猜、不读 Core 的私有状态。
/// </summary>
/// <param name="UserRequested">用户点了断开/关标签。</param>
/// <param name="CredentialAvailable">内存或已保存凭据里还有能用的 secret（私钥托管时为空串也算可用）。</param>
/// <param name="SessionEndedNormally">远端正常结束（收到 EOF / shell 关闭），不是异常。</param>
/// <param name="NetworkInterrupted">平台连通性已判定为离线（<see cref="NetworkStateSnapshot.Online"/> 为 false）。</param>
public readonly record struct DisconnectContext(
    bool UserRequested,
    bool CredentialAvailable,
    bool SessionEndedNormally,
    bool NetworkInterrupted)
{
    /// <summary>默认上下文：不假设用户主动、凭据可用、非正常结束、网络未判定。</summary>
    public static DisconnectContext Default { get; } = new(false, true, false, false);
}

/// <summary>一次重连尝试的结果。生产实现是 T6 的适配器（见 §2.10）。</summary>
/// <param name="Connected">通道已恢复（<c>TerminalSessionState.Connected</c>）。</param>
/// <param name="FailureCause">失败原因；成功时为 null。</param>
/// <param name="CredentialRequired">需要用户重新输入凭据（UI 据此弹一次密码框后走手动重连）。</param>
/// <param name="Detail">给 UI 的一行说明；不得包含密码/密钥/指纹全文。</param>
public readonly record struct ReconnectAttempt(
    bool Connected,
    DisconnectCause? FailureCause,
    bool CredentialRequired,
    string? Detail)
{
    public static ReconnectAttempt Success { get; } = new(true, null, false, null);

    public static ReconnectAttempt Failed(DisconnectCause cause, string? detail = null) =>
        new(false, cause, DisconnectCauses.RequiresUserAction(cause), detail);

    public static ReconnectAttempt NeedsCredentials(string? detail = null) =>
        new(false, DisconnectCause.AuthOrCredentialMissing, true, detail);
}

/// <summary>一个标签的重连状态（对外快照，不可变）。</summary>
public enum ReconnectStatus
{
    /// <summary>没有待重连的任务（已连接或从未断线）。</summary>
    Idle = 0,

    /// <summary>正在退避等待。</summary>
    Waiting = 1,

    /// <summary>正在执行一次重连尝试。</summary>
    Connecting = 2,

    /// <summary>被硬拦截（凭据缺失 / 指纹变化），等用户操作。</summary>
    Blocked = 3,

    /// <summary>自动重连次数用尽，等用户点"立即重连"。</summary>
    Exhausted = 4,

    /// <summary>已停止（用户关闭 / 正常结束 / 标签销毁）。</summary>
    Stopped = 5,
}

/// <summary>
/// 一个标签的重连状态快照。<see cref="ReconnectStatus.Waiting"/> 时
/// <see cref="NextRetryIn"/> 是"还差多久"，T6 的状态栏可直接显示倒计时。
/// </summary>
public sealed record ReconnectState(
    string TabId,
    ReconnectStatus Status,
    int Attempt,
    DisconnectCause? Cause,
    TimeSpan? NextRetryIn,
    string? Detail);
