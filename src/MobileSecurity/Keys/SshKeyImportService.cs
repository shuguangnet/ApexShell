// src/MobileSecurity/Keys/SshKeyImportService.cs（新增）
using System.Security.Cryptography;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum KeyImportStatus
{
    Imported,
    Duplicate,          // 同一份内容已存在（Import 的 reuse 分支返回既有条目）
    NeedsPassphrase,    // 需要口令，或口令不正确
    Rejected
}

public sealed record KeyImportResult(KeyImportStatus Status, SshKeyInfo? Info, string? Message);

/// <summary>
/// 移动端私钥导入编排。把「文件 → byte[] → SshKeyLibrary.Import」这条链上的
/// 三个易错点全部收口：长度上限、公钥嗅探、字节清零。
/// </summary>
public sealed class SshKeyImportService
{
    private readonly SshKeyLibrary library;
    private readonly Func<Guid, bool> exists;

    public SshKeyImportService(SshKeyLibrary library)
    {
        ArgumentNullException.ThrowIfNull(library);
        this.library = library;
        exists = id => library.Entries.ContainsKey(id);
    }

    /// <summary>
    /// 从内存导入。调用方负责把用户选择的文件读进来（见 <see cref="ReadAsync"/>）。
    /// <para>
    /// <paramref name="bytes"/> **不会被本方法保留**：无论成功失败，返回前都会被清零。
    /// 调用方不得在调用后再读它。
    /// </para>
    /// </summary>
    public async Task<KeyImportResult> ImportAsync(string name, byte[] bytes, string? passphrase,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (string.IsNullOrWhiteSpace(name)) return new(KeyImportStatus.Rejected, null, "请输入密钥名称。");

        try
        {
            if (bytes.Length is <= 0 or > MobileKeyInspector.MaxBytes)
                return new(KeyImportStatus.Rejected, null, "请选择有效的 SSH 私钥文件（不超过 1 MB）。");

            if (MobileKeyInspector.LooksLikePublicKey(bytes))
                return new(KeyImportStatus.Rejected, null, "选中的是公钥，请选择配对的 SSH 私钥。");

            bool needsPassphrase;
            try { needsPassphrase = MobileKeyInspector.RequiresPassphrase(bytes); }
            catch (IOException error) { return new(KeyImportStatus.Rejected, null, error.Message); }

            if (needsPassphrase && string.IsNullOrEmpty(passphrase))
                return new(KeyImportStatus.NeedsPassphrase, null, "该私钥受口令保护，请填写私钥密码。");

            int before = library.Entries.Count;

            // Import 是同步的（会解析私钥 + 一次 AES-GCM 写盘），必须离开 UI 线程。
            // 传进去的 bytes 与库内 StoredKey.File 是同一数组（事实 F3），但 Persist 已先落盘，
            // 因此返回后清零是安全的，并能缩短明文私钥在托管堆的存活时间。
            SshKeyInfo info = await Task.Run(() => library.Import(name, bytes, passphrase), cancellationToken)
                .ConfigureAwait(false);

            bool duplicate = library.Entries.Count == before;
            return new(duplicate ? KeyImportStatus.Duplicate : KeyImportStatus.Imported, info, null);
        }
        catch (KeyPasswordRequiredException error)
        {
            return new(KeyImportStatus.NeedsPassphrase, null, error.Message);
        }
        catch (Exception error) when (error is IOException or ArgumentException or OperationCanceledException)
        {
            return new(KeyImportStatus.Rejected, null, error.Message);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>把平台流读进内存（硬上限 1 MB，超限立刻停止读取，不产生任何临时文件）。</summary>
    public static async Task<byte[]> ReadAsync(Stream source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var buffer = new MemoryStream(capacity: 64 * 1024);
        var chunk = new byte[16 * 1024];
        try
        {
            while (true)
            {
                int read = await source.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MobileKeyInspector.MaxBytes)
                    throw new IOException("请选择有效的 SSH 私钥文件（不超过 1 MB）。");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);

            // ToArray() 只复制了结果，MemoryStream 内部缓冲里仍是完整明文私钥。
            // 不清零等于把 §3.3「及时清零」的约束在内存里打了个洞。
            if (buffer.TryGetBuffer(out ArraySegment<byte> exposed) && exposed.Array is { } array)
                CryptographicOperations.ZeroMemory(array.AsSpan(exposed.Offset, exposed.Count));
        }
    }

    public void Delete(Guid id)
    {
        if (!library.Entries.ContainsKey(id)) return;
        library.Delete(id);
    }

    /// <summary>「连接是否还能用这把私钥」的检查（对应 Core 的「此连接使用的私钥已经移除」文案）。</summary>
    public bool IsAvailable(Guid id) => exists(id);
}
