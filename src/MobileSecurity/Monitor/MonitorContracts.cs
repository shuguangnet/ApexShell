using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 一个标签的监控采样门面。成员与 <see cref="TerminalSession"/> 的监控 API **一一对应**
/// （<c>SshTransport.cs:234</c> / <c>:348</c> / <c>:366</c>），不新增语义，不做本地缓存。
/// <para>
/// 存在的理由与 T5 的 <c>ITerminalChannel</c>、T8 的 <c>ISftpFileSession</c> 相同：
/// <see cref="TerminalSession"/> 是 <c>sealed</c> 且构造函数 <c>internal</c>（<c>SshTransport.cs:239,243</c>），
/// 单元测试无法实例化；采样引擎只依赖本接口，则差值、节流、停表、多标签隔离全部可测。
/// </para>
/// <para>
/// **故意不实现 <see cref="IDisposable"/>**：会话所有权属于 T5 的 <c>TerminalSessionChannel</c>
/// （T8 §1.4 的 <c>TerminalChannelDisposal.Release(session, route)</c>）。
/// 监控面板提前 Dispose 会话会让终端与文件面板同时断线。
/// </para>
/// </summary>
public interface IMonitorSession
{
    /// <summary>
    /// 是否具备采样条件。<c>false</c> = 该连接已关闭 Exec Channel
    /// （<c>ServerProfile.EnableExecChannel</c>，<c>Workspace.cs:59</c>）。
    /// <para>
    /// 只能预判，不能保证：Core 的 <c>execChannelEnabled</c> 是 private 字段（<c>SshTransport.cs:226</c>），
    /// 没有公开访问器。运行时仍可能抛 <see cref="InvalidOperationException"/>
    /// （<c>SshTransport.cs:373</c>），由引擎永久降级（见 <c>MonitorEngine</c>）。
    /// </para>
    /// </summary>
    bool SupportsMonitor { get; }

    /// <summary><c>TerminalSession.LastSystemSample</c>（<c>SshTransport.cs:234</c>）：最近一次成功的样本，可能为 null。</summary>
    SystemSnapshot? LastSystemSample { get; }

    /// <summary>
    /// <c>TerminalSession.ReadSystemAsync</c>（<c>SshTransport.cs:348-363</c>）。
    /// 注意 Core 内部会复用同一条 in-flight 请求：本方法被并发调用**不会**产生两次 <c>ps -eo</c>。
    /// </summary>
    Task<SystemSnapshot> ReadSystemAsync(CancellationToken token);

    /// <summary>
    /// <c>TerminalSession.TerminateAsync</c>（<c>SshTransport.cs:366-368</c>）。
    /// lstart 防 PID 复用的校验在 Core 的 <c>LinuxMonitor.TerminateCommand</c>（<c>LinuxMonitor.cs:74-81</c>）内部，
    /// 进程已变化时抛 <see cref="ArgumentException"/>。
    /// </summary>
    Task TerminateAsync(ProcessInfo process, CancellationToken token);
}

/// <summary>监控不可用的固定文案（不依赖 Core 的 internal <c>CoreMessages</c>）。</summary>
public static class MonitorSessionUnavailable
{
    public const string NotConnected = "终端未连接，无法采集服务器资源。请先完成连接。";
    public const string ExecChannelDisabled = "此连接已关闭 Exec Channel，无法采集服务器资源。请在连接设置里启用 Exec Channel 后重新连接。";
    public const string NoAnchor = "该标签还没有可用的 SSH 连接。";
    public const string ParseFailed = "服务器没有返回可识别的 Linux 资源信息。";
}

/// <summary>
/// 生产适配器：逐行转发到 <see cref="TerminalSession"/>。
/// <para>零附加缓冲、零重试、零计时器——节流与单飞全部在 <see cref="MonitorEngine"/>。</para>
/// </summary>
public sealed class TerminalMonitorSession : IMonitorSession
{
    private readonly TerminalSession session;

    /// <summary>
    /// 只允许用**同一条**连接上的会话构造（经 <see cref="ITerminalSftpAnchor.Session"/> 取得）。
    /// <paramref name="execChannelEnabled"/> 来自 <c>ServerProfile.EnableExecChannel</c>。
    /// </summary>
    public TerminalMonitorSession(TerminalSession session, bool execChannelEnabled)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.session = session;
        SupportsMonitor = execChannelEnabled;
    }

    /// <summary>
    /// 来自 <c>ServerProfile.EnableExecChannel</c>（构造时传入）的**预判**。
    /// 运行时仍可能被 Core 拒绝（<c>SshTransport.cs:373</c>），此时由引擎的
    /// <c>MonitorEngine.IsExecDisabled</c> 永久降级——那是"运行时事实"，与这里的"配置预判"分开。
    /// </summary>
    public bool SupportsMonitor { get; }

    public SystemSnapshot? LastSystemSample => session.LastSystemSample;

    public Task<SystemSnapshot> ReadSystemAsync(CancellationToken token) => session.ReadSystemAsync(token);

    public Task TerminateAsync(ProcessInfo process, CancellationToken token) => session.TerminateAsync(process, token);
}

/// <summary>
/// 监控会话工厂。**全项目唯一接触 <see cref="ITerminalSftpAnchor"/> 的监控类型**
/// （与 T8 的 <c>SshSftpSessionFactory</c> 同构）。
/// </summary>
public static class MonitorSessionFactory
{
    /// <summary>
    /// 从终端锚点建一个监控会话。
    /// <para>
    /// 返回 <c>false</c> 只表示"没有会话可用"（终端未连接）。返回 <c>true</c> 且
    /// <paramref name="reason"/> 非空表示"会话可用但 Exec Channel 被关"——
    /// 此时引擎会立即进入永久 Blocked 状态，UI 用 <paramref name="reason"/> 显示指引。
    /// </para>
    /// </summary>
    public static bool TryCreate(
        ITerminalSftpAnchor? anchor,
        ServerProfile? server,
        out IMonitorSession? session,
        out string? reason)
    {
        session = null;
        reason = null;

        TerminalSession? terminal = anchor?.Session;
        if (terminal is null)
        {
            reason = anchor is null ? MonitorSessionUnavailable.NoAnchor : MonitorSessionUnavailable.NotConnected;
            return false;
        }

        bool enabled = server?.EnableExecChannel ?? true;
        session = new TerminalMonitorSession(terminal, enabled);
        if (!enabled) reason = MonitorSessionUnavailable.ExecChannelDisabled;
        return true;
    }
}

/// <summary>标签 → 监控会话（生产实现是宿主页面的 <c>Func&lt;string, ITerminalSftpAnchor?&gt;</c>）。</summary>
public interface IMonitorSessionSource
{
    /// <summary>没有可用连接时返回 <c>null</c>。</summary>
    IMonitorSession? For(string tabId);
}

/// <summary>
/// 用委托实现的 <see cref="IMonitorSessionSource"/>。
/// <para>
/// 生产用法：宿主把与 T8 文件面板**同一个** <c>Func&lt;string, ITerminalSftpAnchor?&gt;</c>
/// （T8 §1.6.1 / §3.4.2 的 <c>Register(..., anchor, ...)</c> 参数）包进来，
/// 于是终端、文件、监控三条链路共享同一条 SSH 连接与同一条路由。
/// </para>
/// </summary>
public sealed class DelegateMonitorSessionSource : IMonitorSessionSource
{
    private readonly Func<string, ITerminalSftpAnchor?> anchors;
    private readonly Func<string, ServerProfile?> servers;

    public DelegateMonitorSessionSource(
        Func<string, ITerminalSftpAnchor?> anchors,
        Func<string, ServerProfile?>? servers = null)
    {
        this.anchors = anchors ?? throw new ArgumentNullException(nameof(anchors));
        this.servers = servers ?? static _ => null;
    }

    public IMonitorSession? For(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return null;
        return MonitorSessionFactory.TryCreate(anchors(tabId), servers(tabId), out IMonitorSession? session, out _)
            ? session
            : null;
    }

    /// <summary>同时拿到不可用原因（宿主建 VM 时用）。</summary>
    public bool TryCreate(string tabId, out IMonitorSession? session, out string? reason)
    {
        session = null;
        reason = null;
        if (string.IsNullOrWhiteSpace(tabId))
        {
            reason = MonitorSessionUnavailable.NoAnchor;
            return false;
        }
        return MonitorSessionFactory.TryCreate(anchors(tabId), servers(tabId), out session, out reason);
    }
}

/// <summary>
/// 连接尚未就绪时的占位会话。存在只为让 <see cref="MonitorEngine"/> 的
/// "Exec Channel 不可用" 路径在同一条代码上被走到（而不是在 UI 里散落分支）：
/// <see cref="SupportsMonitor"/> = <c>false</c> ⇒ 第一次 Tick 就永久 Blocked 且不再读远端。
/// </summary>
public sealed class UnavailableMonitorSession(string reason) : IMonitorSession
{
    public string Reason { get; } = string.IsNullOrWhiteSpace(reason)
        ? MonitorSessionUnavailable.NotConnected
        : reason;

    public bool SupportsMonitor => false;

    public SystemSnapshot? LastSystemSample => null;

    public Task<SystemSnapshot> ReadSystemAsync(CancellationToken token) =>
        Task.FromException<SystemSnapshot>(new InvalidOperationException(Reason));

    public Task TerminateAsync(ProcessInfo process, CancellationToken token) =>
        Task.FromException(new InvalidOperationException(Reason));
}
