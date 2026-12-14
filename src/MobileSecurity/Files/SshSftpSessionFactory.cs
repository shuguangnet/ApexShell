using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 生产实现：唯一接触 <see cref="SshTransport"/> 的 SFTP 代码。
/// <para>
/// 三个硬约束（每条都对应 Core 里的事实）：
/// <list type="number">
/// <item><b>必须带 <c>terminal</c></b>：<c>OpenSftpAsync</c>（<c>SshTransport.cs:46-54</c>）把它传给
///       <c>ConnectAsync</c>，后者用 <c>terminal.MatchesPeer(identity)</c> 取代
///       <c>pins.VerifyInteractive</c>（<c>SshTransport.cs:112-116</c>）：SFTP 因此**只能**连到
///       终端已经验证过的那台主机/那枚指纹，既不会静默接受新指纹，也不会多弹一次确认框。</item>
/// <item><b>必须复用终端的 <see cref="SshRoute"/></b>：否则 <c>RouteKind.Jump</c> 直接抛
///       "跳板机连接已断开"（<c>SshTransport.cs:161-165</c>），带用户名的代理会以空密码认证失败
///       （<c>SshTransport.cs:166-175</c>）。独立建隧道还会绕过第 1 条的指纹绑定。</item>
/// <item><b>不接管路由所有权</b>：<c>SshRoute.Dispose</c> 会把 <c>ProxyPassword</c> 置空
///       （<c>SshTransport.cs:208-213</c>），所以 SFTP 的 Dispose 必须**先于**终端通道。</item>
/// </list>
/// </para>
/// </summary>
public sealed class SshSftpSessionFactory(SshTransport transport, ISshCredentials? credentials = null)
    : ISftpSessionFactory
{
    public async Task<ISftpFileSession> OpenAsync(
        SftpSessionRequest request,
        ITerminalSftpAnchor anchor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(anchor);
        cancellationToken.ThrowIfCancellationRequested();

        TerminalSession terminal = anchor.Session
            ?? throw new IOException("终端尚未连接，无法打开文件面板。");

        string secret = request.Secret ?? ResolveSecret(request.Server);
        RemoteFiles files = await transport
            .OpenSftpAsync(request.Server, secret, cancellationToken, route: anchor.Route, terminal: terminal)
            .ConfigureAwait(false);
        return new SftpFileSession(files);
    }

    /// <summary>
    /// 复刻桌面 <c>SessionPane.xaml.cs:160</c> 的口径：密钥库私钥（<c>ManagedKeyId</c>）不需要 secret，
    /// Core 用 <c>SshKeyLibrary.Open</c> 取私钥（<c>SshTransport.cs:92-100</c>）。
    /// 密码认证必须能取到内存中的密码，否则要求 UI 重新输入——**绝不**把空串当密码去试。
    /// </summary>
    private string ResolveSecret(ServerProfile server)
    {
        if (server.Authentication == AuthenticationKind.PrivateKey && server.ManagedKeyId.HasValue) return string.Empty;

        string? secret = credentials?.Read(server);
        if (secret is null)
        {
            // 非托管私钥（KeyPath）可能自带口令而内存里没有缓存：此时传空串给 Core，
            // 由 SshTransport.LoginKey（SshTransport.cs:92-100）抛
            // "无法解锁 SSH 私钥"——UI 据此提示用户重新输入口令，**不要**在这里提前
            // 报"缺少凭据"，否则用户会去改密码而真正的问题是私钥口令。
            if (server.Authentication == AuthenticationKind.PrivateKey) return string.Empty;
            throw new SftpCredentialRequiredException();
        }
        return secret;
    }
}

/// <summary>
/// <see cref="RemoteFiles"/> 的逐行转发适配器。**不做缓存、不做重试、不吞异常**：
/// 所有行为（临时文件、续传、权限保留、SHA-256 冲突检测）都留在 Core，桌面与移动端因此同源。
/// </summary>
internal sealed class SftpFileSession(RemoteFiles files) : ISftpFileSession
{
    public string Home => files.Home;

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken) =>
        files.ListAsync(path, cancellationToken);

    public Task<IReadOnlyList<TransferPlan>> PlanAsync(bool upload, string local, string remote,
        CancellationToken cancellationToken) => files.PlanAsync(upload, local, remote, cancellationToken);

    public Task TransferAsync(TransferPlan plan, IProgress<long>? progress, CancellationToken cancellationToken) =>
        files.TransferAsync(plan, progress, cancellationToken);

    public Task DiscardPartialAsync(TransferPlan plan, CancellationToken cancellationToken) =>
        files.DiscardPartialAsync(plan, cancellationToken);

    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken) =>
        files.ExistsAsync(path, cancellationToken);

    public Task CreateEmptyAsync(string path, CancellationToken cancellationToken) =>
        files.CreateEmptyAsync(path, cancellationToken);

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) =>
        files.CreateDirectoryAsync(path, cancellationToken);

    public Task RenameAsync(string current, string updated, CancellationToken cancellationToken) =>
        files.RenameAsync(current, updated, cancellationToken);

    public Task RemoveAsync(string path, bool directory, CancellationToken cancellationToken) =>
        files.RemoveAsync(path, directory, cancellationToken);

    public Task SetModeAsync(string path, string digits, CancellationToken cancellationToken) =>
        files.SetModeAsync(path, digits, cancellationToken);

    public Task<RemoteDocument> OpenTextAsync(string path, string fallback, CancellationToken cancellationToken) =>
        files.OpenTextAsync(path, fallback, cancellationToken);

    public Task<RemoteDocument> SaveTextAsync(RemoteDocument document, string text, CancellationToken cancellationToken) =>
        files.SaveTextAsync(document, text, cancellationToken);

    public void Dispose() => files.Dispose();
}
