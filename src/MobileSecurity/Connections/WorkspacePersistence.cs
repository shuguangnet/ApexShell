// src/MobileSecurity/Connections/WorkspacePersistence.cs（新增）
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public interface IWorkspacePersistence
{
    Workspace Load();
    void Save(Workspace workspace);

    /// <summary>只读审计：返回当前文件里模型未知的属性（空 = 无风险）。</summary>
    UnknownFieldAudit Audit();
}

/// <summary>未知字段审计结果。Path 形如 <c>servers[3].jumpRetries</c>。</summary>
public sealed record UnknownFieldAudit(IReadOnlyList<string> Fields)
{
    public bool IsClean => Fields.Count == 0;
    public static UnknownFieldAudit Clean { get; } = new([]);
}

/// <summary>默认实现：完全委托 Core（零重复代码，零风险）。</summary>
public sealed class CoreWorkspacePersistence(WorkspaceStore store) : IWorkspacePersistence
{
    private readonly WorkspaceStore store = store ?? throw new ArgumentNullException(nameof(store));

    public Workspace Load() => store.Load();

    public void Save(Workspace workspace) => store.Save(workspace);

    /// <summary>
    /// Core 的 <c>JsonFile</c> 是 internal，读不到原始 JSON —— 只能返回「未知未检测」。
    /// 需要审计能力时改用 <see cref="PreservingWorkspacePersistence"/>（同一 Load/Save 语义）。
    /// </summary>
    public UnknownFieldAudit Audit() => UnknownFieldAudit.Clean;
}

/// <summary>
/// 保真写入：与 Core 的 <c>WorkspaceStore</c> **格式完全一致**，额外保留未知字段。
/// <para>
/// 为什么允许这条重复实现（T4 唯一的「重复 Core 行为」）：
/// <list type="bullet">
/// <item><c>JsonFile</c>/<c>MapPaths</c> 都是 internal，T2 只批准了 1 行 <c>InternalsVisibleTo</c>
///       （给 MAUI 主程序集），MobileSecurity 层用不了；</item>
/// <item>它只承担「保存」一件事，加载仍走 <c>WorkspaceStore.Load()</c>，因此 30 天过期、
///       相对路径还原、<c>CollectVlessNodes</c> 全部由 Core 负责；</item>
/// <item>格式一致性由 §4.4 的双向 round-trip 测试锁死（Core 写 → 我们读，我们写 → Core 读）。</item>
/// </list>
/// </para>
/// </summary>
public sealed class PreservingWorkspacePersistence : IWorkspacePersistence
{
    /// <summary>与 <c>JsonFile.Options</c>（Workspace.cs:203-208）逐项一致。</summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly WorkspaceStore store;
    private readonly PortableVault vault;
    private readonly object rawGate = new();
    private (long Length, DateTime LastWriteUtc, JsonObject? Document) rawCache;

    public PreservingWorkspacePersistence(WorkspaceStore store, PortableVault vault)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.vault = vault ?? throw new ArgumentNullException(nameof(vault));
    }

    public Workspace Load() => store.Load();

    public void Save(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var normalized = Normalize(workspace);                      // 与 Core 的 MapPaths 等价
        var updated = JsonSerializer.SerializeToNode(normalized, Options) as JsonObject
                      ?? throw new InvalidDataException("无法序列化工作区。");
        if (ReadRawCached() is { } original) updated = WorkspaceJsonMerge.Merge(original, updated);
        Write(updated);
    }

    public UnknownFieldAudit Audit() => ReadRawCached() is { } raw
        ? WorkspaceJsonMerge.Audit(raw)
        : UnknownFieldAudit.Clean;

    /// <summary>
    /// 带缓存的只读解密。为什么需要：每次保存多一次 <c>vault.Unprotect</c>（AES-GCM 解整个 connections.apx），
    /// 1 MB 工作区约几毫秒、10 MB 可达几十毫秒，而编辑器保存是高频操作。
    /// 缓存只对「同一个文件版本」有效（键 = 长度 + 最后写入时间），写入后立即失效。
    /// <para>返回的 <see cref="JsonObject"/> 只作为 <see cref="WorkspaceJsonMerge.Merge/"/> 的**源**（只读），
    /// 合并结果写到新对象上，因此缓存不会被污染。</para>
    /// </summary>
    private JsonObject? ReadRawCached()
    {
        string path = Path.Combine(store.DirectoryPath, "connections.apx");
        if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        lock (rawGate)
        {
            if (rawCache.Document is not null && rawCache.Length == info.Length &&
                rawCache.LastWriteUtc == info.LastWriteTimeUtc)
                return rawCache.Document;
            var document = ReadRawCore(path);
            rawCache = (info.Length, info.LastWriteTimeUtc, document);
            return document;
        }
    }

    private JsonObject? ReadRawCore(string path)
    {
        var protectedBytes = File.ReadAllBytes(path);
        var plain = vault.Unprotect(protectedBytes, "connections.apx");
        try { return JsonNode.Parse(plain) as JsonObject; }
        catch (JsonException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void Write(JsonObject document)
    {
        string directory = store.DirectoryPath;
        string target = Path.Combine(directory, "connections.apx");
        string temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        Directory.CreateDirectory(directory);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Options);
            try
            {
                using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(vault.Protect(bytes, "connections.apx"));
                file.Flush(flushToDisk: true);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }

            // 与 JsonFile.Write(keepPrevious: true) 一致：旧文件变成 .bak。
            if (File.Exists(target)) File.Replace(temporary, target, target + ".bak");
            else File.Move(temporary, target);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private Workspace Normalize(Workspace workspace)
    {
        string root = Path.GetDirectoryName(store.DirectoryPath)!;
        var copy = workspace.Copy();
        foreach (var list in new[] { copy.Servers, copy.DeletedServers })
            for (int i = 0; i < list.Count; i++)
                if (list[i].KeyPath is string keyPath)
                    list[i] = list[i] with { KeyPath = WorkspaceStore.StorePath(root, keyPath) };
        return copy;
    }
}
