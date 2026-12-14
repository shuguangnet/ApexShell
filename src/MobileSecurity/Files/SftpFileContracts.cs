using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 与**已有终端会话**共享同一 SSH 连接的锚点。
/// <para>
/// 为什么必须有它：<c>SshTransport.OpenSftpAsync</c>（<c>SshTransport.cs:46-54</c>）的
/// <c>terminal</c> 参数会把主机密钥校验改为 <c>TerminalSession.MatchesPeer</c>
/// （<c>SshTransport.cs:110-121</c>），并且 <c>SshTransport.CreateConnectionInfo</c>
/// 对 <c>RouteKind.Jump</c> 要求传入**同一条跳板机隧道**得到的 <c>SshRoute</c>
/// （<c>SshTransport.cs:161-165</c>），对带用户名的 Http/Socks 代理要求
/// <c>SshRoute.ProxyPassword</c>（<c>SshTransport.cs:166-175</c>）。
/// 因此文件面板**绝不**独立建隧道：路由与终端共用同一个对象，所有权仍属于终端通道
/// （<c>SshRoute.Dispose</c> 会清空 <c>ProxyPassword</c>，所以 SFTP 必须先关）。
/// </para>
/// <para>
/// 由 T5 的 <c>TerminalSessionChannel</c> 实现（见 §1.4 的 3 行增量）。
/// </para>
/// </summary>
public interface ITerminalSftpAnchor
{
    /// <summary>同一条连接上的终端会话；<c>null</c> = 终端未连接（无法打开 SFTP）。</summary>
    TerminalSession? Session { get; }

    /// <summary>终端会话持有的路由对象（可能为 <c>null</c>）；**本接口的调用方不得 Dispose**。</summary>
    SshRoute? Route { get; }
}

/// <summary>
/// 打开一条 SFTP 通道所需的非机密参数。
/// <para>
/// <see cref="Secret"/> 为 <c>null</c> 时由 <c>SshSftpSessionFactory</c> 从
/// <c>ISshCredentials</c>（Core 的 <c>PortableVault.cs:191-196</c>）读取；
/// 密钥库私钥（<c>ManagedKeyId</c> 非空）按桌面口径传空串（<c>SshTransport.cs:92-100</c>）。
/// </para>
/// </summary>
public sealed record SftpSessionRequest(ServerProfile Server, string? Secret = null);

/// <summary>SFTP 需要重新输入凭据（内存中没有可用的密码）。UI 据此弹一次密码框后重试。</summary>
public sealed class SftpCredentialRequiredException()
    : IOException("文件面板需要重新输入登录凭据。")
{
}

/// <summary>
/// 一条 SFTP 通道的门面。成员与 <see cref="RemoteFiles"/> 的 public API **一一对应**
/// （<c>RemoteFiles.cs</c> / <c>RemoteFiles.Transfers.cs</c> / <c>RemoteFiles.Editing.cs</c>），
/// 不新增语义、不做本地缓存。
/// <para>
/// 存在的唯一理由与 T5 的 <c>ITerminalChannel</c> 相同：<see cref="RemoteFiles"/> 的构造函数是
/// <c>internal</c>（<c>RemoteFiles.cs:14</c>），只能由 <c>SshTransport.OpenSftpAsync</c> 创建，
/// 单元测试无法实例化。文件面板只依赖本接口，则导航/队列/文本编辑全部可测。
/// </para>
/// </summary>
public interface ISftpFileSession : IDisposable
{
    /// <summary><c>RemoteFiles.Home</c>（= <c>SftpClient.WorkingDirectory</c>）。</summary>
    string Home { get; }

    /// <summary><c>RemoteFiles.ListAsync</c>：已按"目录优先、名称不区分大小写"排序，含 <c>Mode</c>/<c>Owner</c>。</summary>
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken);

    /// <summary><c>RemoteFiles.PlanAsync</c>：单文件时恰好返回 1 条计划（<paramref name="Directory"/> 为 false）。</summary>
    Task<IReadOnlyList<TransferPlan>> PlanAsync(bool upload, string local, string remote, CancellationToken cancellationToken);

    /// <summary><c>RemoteFiles.TransferAsync</c>：自带续传、临时文件、覆盖前的内容/时间校验与模式保留。</summary>
    Task TransferAsync(TransferPlan plan, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <summary><c>RemoteFiles.DiscardPartialAsync</c>：删除本次任务的 <c>.partial</c>（上传在远端、下载在本地）。</summary>
    Task DiscardPartialAsync(TransferPlan plan, CancellationToken cancellationToken);

    Task<bool> ExistsAsync(string path, CancellationToken cancellationToken);

    Task CreateEmptyAsync(string path, CancellationToken cancellationToken);

    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken);

    Task RenameAsync(string current, string updated, CancellationToken cancellationToken);

    Task RemoveAsync(string path, bool directory, CancellationToken cancellationToken);

    Task SetModeAsync(string path, string digits, CancellationToken cancellationToken);

    Task<RemoteDocument> OpenTextAsync(string path, string fallback, CancellationToken cancellationToken);

    Task<RemoteDocument> SaveTextAsync(RemoteDocument document, string text, CancellationToken cancellationToken);
}

/// <summary>
/// SFTP 会话工厂。<see cref="SshSftpSessionFactory"/> 是生产实现（唯一接触 <c>SshTransport</c> 的类）。
/// </summary>
public interface ISftpSessionFactory
{
    Task<ISftpFileSession> OpenAsync(SftpSessionRequest request, ITerminalSftpAnchor anchor, CancellationToken cancellationToken);
}

/// <summary>
/// 一个标签的 SFTP 通道容器。**每个标签一个实例**（不共享），因为
/// <see cref="RemoteFiles.Home"/> 来自各自的 <c>SftpClient.WorkingDirectory</c>
/// （<c>RemoteFiles.cs:17</c>）：共享会让两个标签的 <c>~</c> 展开互相污染。
/// <para>
/// 两条通道、两个 <c>SshClient</c>：<c>RemoteFiles</c> 的 <c>SemaphoreSlim gate</c>
/// （<c>RemoteFiles.cs:11</c>）在**整个** <c>TransferAsync</c> 期间被持有，所以
/// 「列表/导航」与「传输」共用一条通道会让 40 s 的目录读取排在一次大文件传输后面。
/// 控制通道（列表/文本/文件操作）与传输通道分开，二者仍通过**同一个**
/// <see cref="ITerminalSftpAnchor"/> 建立，主机指纹校验与路由完全一致。
/// </para>
/// </summary>
public interface ISftpTabSessions
{
    string TabId { get; }

    /// <summary>控制通道（可能尚未打开）。</summary>
    ISftpFileSession? Control { get; }

    /// <summary>传输通道（可能尚未打开）。</summary>
    ISftpFileSession? Transfer { get; }

    bool IsOpen { get; }

    /// <summary>打开（或复用）控制通道。</summary>
    Task<ISftpFileSession> GetControlAsync(CancellationToken cancellationToken);

    /// <summary>打开（或复用）传输通道；仅在队列有任务时调用。</summary>
    Task<ISftpFileSession> EnsureTransferAsync(CancellationToken cancellationToken);

    /// <summary>关闭传输通道（队列空闲 / 切后台 / 重连前）。</summary>
    void DropTransfer();

    /// <summary>
    /// 关闭控制通道并丢弃它（导航 40 s 超时后调用）。
    /// <para>
    /// 为什么必须丢弃而不是继续用：<see cref="RemoteFiles"/> 的 <c>SemaphoreSlim</c> 在超时的
    /// 那次 <c>ListAsync</c> 里被持有过，而 <c>SftpClient.OperationTimeout</c> 是 60 s
    /// （<c>SshTransport.cs:48-52</c>）；如果底层管道已经卡住，下一次列表会再等 60 s。
    /// 换一条通道是唯一不需要改 Core 的恢复手段（重连仍走同一个 <c>ITerminalSftpAnchor</c>，
    /// 因此指纹校验与路由不变）。
    /// </para>
    /// </summary>
    void DropControl();
}

/// <summary>目录导航失败的分类（供状态条与重试用例断言）。</summary>
public enum SftpNavigationFailureKind
{
    /// <summary>40 s 内未完成（桌面 <c>SessionPane.Files.cs:172</c> 同口径）。</summary>
    Timeout = 0,

    /// <summary>目录不可达（不存在 / 无权限 / 不支持链接）。</summary>
    Rejected = 1,

    /// <summary>SFTP 尚未就绪（终端未连接 / 凭据缺失）。</summary>
    NotConnected = 2,

    /// <summary>调用方取消（不是错误，UI 不提示）。</summary>
    Canceled = 3,
}

public sealed record SftpNavigationFailure(SftpNavigationFailureKind Kind, string Message, string? Path = null);

/// <summary>一次目录导航后的完整视图快照（事件参数，避免 UI 读到半更新状态）。</summary>
public sealed record SftpDirectoryView(
    string? Path,
    string? Home,
    IReadOnlyList<RemoteEntry> Entries,
    int Total,
    SftpNavigationFailure? Failure);

/// <summary>
/// 把导航结果回报给 T7 的 <c>SftpTerminalSyncCoordinator</c>。
/// <para>
/// 为什么不直接调用协同器：① 让 <c>src/MobileSecurity/Files/</c> 只依赖 T7 的
/// 3 成员契约 <c>ISftpDirectoryNavigator</c>（<c>T7 §3.1</c>），不依赖协同器内部；
/// ② 单测里可以用记录型替身断言"Terminal 来源绝不反向注入 cd"这条硬约束。
/// 生产实现见 <c>src/Mobile/Features/Files/SftpSyncWiring.cs</c>。
/// </para>
/// </summary>
public interface ISftpNavigationReporter
{
    /// <summary>用户发起的导航成功后调用（对应 <c>coordinator.OnUserDirectoryAsync</c>，允许注入 cd）。</summary>
    Task OnNavigatedByUserAsync(string tabId, string path, CancellationToken cancellationToken);

    /// <summary>终端驱动的导航成功后调用（对应 <c>coordinator.OnTerminalDirectory</c>，**只同步不注入**）。</summary>
    void OnNavigatedByTerminal(string tabId, string? path);
}

/// <summary>
/// 延迟导出目标：iOS 的 <c>UIDocumentPicker</c> 导出模式要求**文件已存在**，
/// 所以下载先落到私有暂存，再由本接口把暂存文件交给系统选择器。
/// <para>
/// 与 <see cref="IFileDestination"/> 的分工：那边是"先选目标、再写字节"（Android SAF）；
/// 这边是"先有文件、再选位置"（iOS）。两条路都保证**绝不**把明文留在 App 私有目录之外
/// 无人清理：导出成功/失败后由 <c>SftpTransferQueue</c> 释放暂存。
/// </para>
/// <para>
/// <paramref name="stagedPath"/> 只传给平台实现（同进程的 MAUI 层），**不进 ViewModel/日志**。
/// </para>
/// </summary>
public interface ISftpExportTarget
{
    /// <summary>把暂存文件导出到用户选择的位置；<c>false</c> = 用户取消或失败。</summary>
    Task<bool> ExportAsync(string stagedPath, string suggestedName, CancellationToken cancellationToken);
}

/// <summary>手机单屏：终端 / 文件 双视图切换；平板：分栏。</summary>
public enum SftpViewMode
{
    Terminal = 0,
    Files = 1,
}

public enum SftpPaneLayout
{
    /// <summary>单屏：同时只显示一个视图。</summary>
    Single = 0,

    /// <summary>分栏：终端与文件并列。</summary>
    Split = 1,
}
