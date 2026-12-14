using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 远端文本文件的只读预览与轻量编辑。**所有安全行为都在 Core**（本类不加逻辑、只加门禁）：
/// <list type="bullet">
/// <item>4 MiB 上限与"普通文件 + 非符号链接"判定：<c>RemoteFiles.Editing.cs:17-26</c>；</item>
/// <item>编码保留（UTF-8 / UTF-16 LE / BE + BOM，回退到连接编码）、换行风格保留：
///       <c>RemoteFiles.Editing.cs:29-50</c>、<c>SaveTextAsync</c> 的 <c>ReplaceLineEndings</c>；</item>
/// <item>保存前用 SHA-256 对比"打开时的内容"与"服务器当前内容"，防止覆盖别人的修改：
///       <c>RemoteFiles.Editing.cs:90-92</c>；</item>
/// <item>保存走"临时文件 + 拷权限 + POSIX rename"，并拒绝特殊权限位与类型变化：
///       <c>RemoteFiles.Editing.cs:52-69</c>、<c>:71-104</c>。</item>
/// </list>
/// <para>
/// 移动端在 Core 之前多一道门禁（<see cref="CanEdit"/>）：超大文件在**打开前**就给出
/// "请下载后编辑"的提示，而不是让 Core 抛异常后再回滚 UI 状态。
/// </para>
/// </summary>
public sealed class SftpTextDocumentService(ISftpTabSessions sessions)
{
    /// <summary>与 <c>RemoteFiles.Editing.cs:14</c> 的 <c>private const int MaxText = 4 * 1024 * 1024</c> 一致。</summary>
    public const int MaxTextBytes = 4 * 1024 * 1024;

    public ISftpTabSessions Sessions { get; } = sessions ?? throw new ArgumentNullException(nameof(sessions));

    /// <summary>是否走文本编辑器（否则只能下载导出，或提示"二进制文件"）。</summary>
    public static bool CanEdit(RemoteEntry? entry) => entry is { Directory: false, SymbolicLink: false } &&
        entry.Size <= MaxTextBytes;

    /// <summary>打开（只读预览 + 待编辑）。<paramref name="fallbackEncoding"/> 传连接编码（<c>ServerProfile.Encoding</c>）。</summary>
    public async Task<RemoteDocument> OpenAsync(
        RemoteEntry entry,
        string fallbackEncoding,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackEncoding);
        EnsureEditable(entry);

        ISftpFileSession session = await Sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
        return await session.OpenTextAsync(entry.Path, fallbackEncoding, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 保存写回。**冲突不吞**：Core 抛"服务器文件已被其他人修改，未覆盖"时原样上抛，
    /// UI 必须保留编辑内容并提示用户复制/重新打开（桌面 <c>RemoteEditorWindow</c> 同口径）。
    /// </summary>
    public async Task<RemoteDocument> SaveAsync(
        RemoteDocument document,
        string text,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(text);

        ISftpFileSession session = await Sessions.GetControlAsync(cancellationToken).ConfigureAwait(false);
        return await session.SaveTextAsync(document, text, cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureEditable(RemoteEntry entry)
    {
        if (entry.Directory) throw new IOException("不能把目录当文本文件打开。");
        if (entry.SymbolicLink) throw new IOException("请打开链接的实际目标文件。");
        if (entry.Size > MaxTextBytes)
            throw new IOException("编辑器支持 4 MiB 以内的普通文本文件，请下载后编辑。");
    }
}
