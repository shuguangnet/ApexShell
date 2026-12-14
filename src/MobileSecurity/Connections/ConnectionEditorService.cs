// src/MobileSecurity/Connections/ConnectionEditorService.cs（新增）
using System.Security.Cryptography;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>一次保存请求。<see cref="Secret"/> 为 null = 用户没有输入新密码（沿用已保存的）。</summary>
public sealed record ConnectionSaveRequest(
    ServerProfile? Original,
    ConnectionDraft Draft,
    string? Secret,
    bool ClearSavedSecret = false);

public enum ConnectionSaveStatus
{
    Saved,
    /// <summary>需要密码但本机没有已保存的凭据，且登录身份已变化。</summary>
    NeedsSecret,
    /// <summary>连接已保存，但凭据写入失败（不能回滚连接：用户可能只想改名字）。</summary>
    SecretSaveFailed,
    Rejected,
}

public sealed record ConnectionSaveResult(
    ConnectionSaveStatus Status,
    ServerProfile? Profile,
    string? Message,
    ServerProfile? CredentialsClearedFor = null);

/// <summary>
/// 连接保存的唯一编排点。顺序刻意与桌面 <c>MainWindow.SaveServer</c>（MainWindow.xaml.cs:500-535）一致：
/// <code>
/// 1. draft.Apply(original)        ← 无损合并（唯一生成 ServerProfile 的地方）
/// 2. ConnectionValidation.ForSave ← 字段/私钥/跳板机/端口映射
/// 3. repository.Add/Update        ← 先落盘（失败则内存不变）
/// 4. credentials.Save(updated)    ← 用**新** profile 的 identity
/// 5. credentials.Forget(previous) ← 仅当登录身份变化；用**旧** profile 的 identity
/// </code>
/// 第 4、5 步顺序不可交换：identity 相同时它们命中同一条目，反序会把刚存的密码删掉（F3）。
/// </summary>
public sealed class ConnectionEditorService
{
    private readonly ConnectionRepository repository;
    private readonly MobileCredentials credentials;
    private readonly SshKeyLibrary keys;

    public ConnectionEditorService(ConnectionRepository repository, MobileCredentials credentials, SshKeyLibrary keys)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(keys);
        this.repository = repository;
        this.credentials = credentials;
        this.keys = keys;
    }

    public ConnectionRepository Repository => repository;

    /// <summary>某把私钥被多少条连接引用（含回收站），与桌面 <c>KeyUses</c> 同口径。</summary>
    public int KeyUses(Guid keyId) =>
        repository.Workspace.Servers.Concat(repository.Workspace.DeletedServers).Count(s => s.ManagedKeyId == keyId);

    public ConnectionSaveResult Save(ConnectionSaveRequest request, Guid? newId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var original = request.Original;
        var draft = request.Draft;

        // ── 1) 无损合并 ────────────────────────────────────────────────────────
        var id = original?.Id ?? newId ?? Guid.NewGuid();
        ServerProfile preview;
        try { preview = draft.Apply(original, id); }
        catch (ArgumentException error) { return Rejected(error.Message); }

        // ── 2) 校验 ────────────────────────────────────────────────────────────
        bool KeyExists(Guid keyId) => keys.Entries.ContainsKey(keyId);
        try { ConnectionValidation.ForSave(preview, repository.Workspace, KeyExists); }
        catch (ArgumentException error) { return Rejected(error.Message); }

        // ── 3) 凭据前置决策（必须在落盘前算，避免「已保存但密码丢了」）──────────
        bool needsPassword = preview.Protocol == ProtocolKind.Ssh &&
                             preview.Authentication == AuthenticationKind.Password;
        bool hadSaved = original is not null && credentials.HasPassword(original);
        bool loginChanged = original is not null && !SameCredentialIdentity(original, preview);
        bool secretProvided = !string.IsNullOrEmpty(request.Secret);

        if (needsPassword && !secretProvided && !hadSaved)
            return new(ConnectionSaveStatus.NeedsSecret, preview, "请输入登录密码。");
        if (needsPassword && !secretProvided && hadSaved && loginChanged)
            return new(ConnectionSaveStatus.NeedsSecret, preview, "登录地址或用户名已更改，请重新输入密码。");

        // ── 4) 落盘（Repository 内部会再 Apply 一次；Apply 是纯函数，幂等）──────
        ServerProfile saved;
        try
        {
            saved = original is null
                ? repository.Add(draft, KeyExists, id)
                : repository.Update(original, draft, KeyExists);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Rejected(error.Message);
        }

        // ── 5) 凭据：先 Save 新，再 Forget 旧 ──────────────────────────────────
        ServerProfile? cleared = null;
        try
        {
            if (request.ClearSavedSecret && original is not null)
            {
                credentials.Forget(original);
                cleared = original;
            }
            if (secretProvided) credentials.Save(saved, request.Secret!);
            else if (loginChanged && original is not null && hadSaved)
            {
                // 登录身份变了但用户没给新密码：旧密码已无法用于新身份，必须清掉（F3）。
                credentials.Forget(original);
                cleared = original;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
                                          or ArgumentException)
        {
            return new(ConnectionSaveStatus.SecretSaveFailed, saved, "连接已保存，密码未能保存。", cleared);
        }

        return new(ConnectionSaveStatus.Saved, saved, null, cleared);
    }

    /// <summary>
    /// 删除到回收站，并按桌面语义清理「单独删除」的凭据（F2）。
    /// <para>
    /// 返回 <see cref="DeletionReport"/> 而不只是 <see cref="DeletionOutcome"/>：凭据清除可能失败（文件锁、
    /// 加密文件损坏），UI 必须能提示「N 条连接的凭据未能清除」（桌面 MainWindow.xaml.cs:602-604 同款）。
    /// 连接本身已进回收站，因此凭据失败不能回滚删除。
    /// </para>
    /// </summary>
    public DeletionReport Delete(IReadOnlySet<Guid> serverIds, IReadOnlySet<Guid> groupIds)
    {
        var outcome = repository.Delete(serverIds, groupIds);
        int failed = 0;
        foreach (var server in outcome.Standalone)
        {
            try { credentials.Forget(server); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            { failed++; }
        }
        return new DeletionReport(outcome, failed);
    }

    /// <summary>从回收站恢复。凭据未被删除（随分组删除的）→ 恢复后仍可免输入。</summary>
    public RestoreOutcome Restore(IReadOnlySet<Guid> serverIds, IReadOnlySet<Guid> groupIds) =>
        repository.Restore(serverIds, groupIds);

    /// <summary>
    /// 登录身份是否相同。逐条对齐 <c>SshCredentialIdentity.For</c>（PortableVault.cs:270-276）
    /// 与 RDP 分支（:205-214）：
    /// SSH = host + port + user + authentication + keyPath；RDP = host + port + user。
    /// 这是「要不要 Forget 旧凭据」的唯一判据。
    /// </summary>
    public static bool SameCredentialIdentity(ServerProfile a, ServerProfile b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Protocol != b.Protocol) return false;
        if (!a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.Port != b.Port) return false;
        if (!string.Equals(a.Username, b.Username, StringComparison.Ordinal)) return false;
        if (a.Protocol == ProtocolKind.Rdp) return true;
        return a.Authentication == b.Authentication &&
               a.ManagedKeyId == b.ManagedKeyId &&
               string.Equals(a.KeyPath, b.KeyPath, StringComparison.OrdinalIgnoreCase);
    }

    private static ConnectionSaveResult Rejected(string message) =>
        new(ConnectionSaveStatus.Rejected, null, message);
}
