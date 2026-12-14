using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 一个终端标签的 SFTP 通道容器：**控制通道**（列表 / 文本 / 文件操作）与
/// **传输通道**（上传下载，按需打开）分离，两条都通过同一个
/// <see cref="ITerminalSftpAnchor"/> 建立。
/// <para>
/// 为什么需要两条：<c>RemoteFiles</c> 用一把 <c>SemaphoreSlim</c> 串行化**全部**操作
/// （<c>RemoteFiles.cs:11</c>、<c>WithClientAsync</c> 在 <c>RemoteFiles.cs:139-150</c>），
/// 而 <c>TransferAsync</c> 在**整个**文件传输期间持有它（<c>RemoteFiles.Transfers.cs:152</c>）——
/// 桌面因此出现"传大文件时点目录要等到传输结束"的现象。移动端把两者拆到两条通道上：
/// 目录导航永远不会排在一次 500 MB 上传后面。
/// </para>
/// <para>
/// 生命周期（**顺序不可交换**）：
/// <c>DropTransfer()</c> → <c>Dispose()</c>（两条 SFTP）→ 终端通道 Dispose（内含 <c>SshRoute.Dispose</c>）。
/// 反序会让 <c>SshRoute.ProxyPassword</c> 被提前置空（<c>SshTransport.cs:208-213</c>）。
/// </para>
/// </summary>
public sealed class SftpTabSessions(
    string tabId,
    ISftpSessionFactory factory,
    Func<SftpSessionRequest?> request,
    Func<ITerminalSftpAnchor?> anchor) : ISftpTabSessions, IDisposable
{
    private readonly SemaphoreSlim openGate = new(1, 1);
    private ISftpFileSession? control;
    private ISftpFileSession? transfer;
    private int disposed;

    public string TabId { get; } = string.IsNullOrEmpty(tabId)
        ? throw new ArgumentException("标签 id 不能为空。", nameof(tabId))
        : tabId;

    public ISftpFileSession? Control => Volatile.Read(ref control);

    public ISftpFileSession? Transfer => Volatile.Read(ref transfer);

    public bool IsOpen => Control is not null;

    public async Task<ISftpFileSession> GetControlAsync(CancellationToken cancellationToken)
    {
        if (Control is { } opened) return opened;
        return await OpenAsync(forTransfer: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ISftpFileSession> EnsureTransferAsync(CancellationToken cancellationToken)
    {
        if (Transfer is { } opened) return opened;
        return await OpenAsync(forTransfer: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ISftpFileSession> OpenAsync(bool forTransfer, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await openGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ISftpFileSession? existing = forTransfer ? Transfer : Control;
            if (existing is not null) return existing;

            SftpSessionRequest sessionRequest = request()
                ?? throw new IOException("文件面板尚未就绪，请先完成连接。");
            ITerminalSftpAnchor sessionAnchor = anchor()
                ?? throw new IOException("终端尚未连接，无法打开文件面板。");

            cancellationToken.ThrowIfCancellationRequested();
            ISftpFileSession opened = await factory
                .OpenAsync(sessionRequest, sessionAnchor, cancellationToken)
                .ConfigureAwait(false);

            // 打开期间标签可能已被关闭（用户切走后立刻关标签）：谁先 Dispose 谁说了算。
            if (Volatile.Read(ref disposed) != 0)
            {
                opened.Dispose();
                throw new ObjectDisposedException(nameof(SftpTabSessions));
            }

            if (forTransfer) Volatile.Write(ref transfer, opened);
            else Volatile.Write(ref control, opened);
            return opened;
        }
        finally
        {
            openGate.Release();
        }
    }

    public void DropTransfer()
    {
        ISftpFileSession? closing = Interlocked.Exchange(ref transfer, null);
        closing?.Dispose();
    }

    public void DropControl()
    {
        ISftpFileSession? closing = Interlocked.Exchange(ref control, null);
        closing?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        // 先传输后控制：与上面的注释同源（路由所有权在终端通道，两条都必须在它之前关）。
        Interlocked.Exchange(ref transfer, null)?.Dispose();
        Interlocked.Exchange(ref control, null)?.Dispose();
        // 不 Dispose openGate：与一次进行中的 OpenAsync 并发时，它 finally 里的
        // openGate.Release() 会抛 ObjectDisposedException 并盖掉真正的取消/超时异常
        // （与 SftpDirectoryNavigator.Dispose 的理由相同）。SemaphoreSlim 未用 WaitHandle
        // 时不持有 OS 句柄，不释放不会泄漏。
    }
}
