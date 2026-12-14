// src/MobileSecurity/Backup/WorkspaceArchiveService.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum RollbackOutcome
{
    /// <summary>没有切换过，无需回滚。</summary>
    NotNeeded,
    /// <summary>已切回设备密钥。</summary>
    Restored,
    /// <summary>切回时发现 header 已经是设备密钥（上一次其实成功了）。</summary>
    AlreadyRestored,
    /// <summary>header 停在用户主密码，已通过重新打开 + 重包切回。</summary>
    RestoredViaReopen,
    /// <summary>无法自动恢复：header 状态未知或已损坏，必须人工恢复。</summary>
    Unrecoverable
}

public sealed record ExportResult(bool Succeeded, RollbackOutcome Rollback, string? Error);

/// <summary>
/// 带「临时切换包裹口令」的 .apexbak 导出。
/// <para>
/// 为什么必须切换：备份里第 0 槽是 workspace.key 的原始字节，而移动端 header 由设备密钥包裹。
/// 若不切，用户拿到 .apexbak 后在桌面端无法用「自己记得的主密码」打开。
/// </para>
/// <para>
/// 崩溃安全：<see cref="PendingKeySwitch"/> 在切换前写入标记（不含任何秘密），
/// 冷启动由 <see cref="VaultService.OpenAsync"/> 识别并引导用户输主密码（P2）。
/// </para>
/// </summary>
public sealed class WorkspaceArchiveService
{
    private readonly VaultSession session;
    private readonly IArchiveWriter writer;
    private readonly IFileStaging staging;
    private readonly string pendingMarkerPath;

    public WorkspaceArchiveService(VaultSession session, IArchiveWriter writer, IFileStaging staging,
        string pendingMarkerPath)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(staging);
        ArgumentException.ThrowIfNullOrWhiteSpace(pendingMarkerPath);
        this.session = session;
        this.writer = writer;
        this.staging = staging;
        this.pendingMarkerPath = pendingMarkerPath;
    }

    /// <summary>
    /// 导出到用户选择的位置（经 <see cref="IFileStaging"/> 中转，因此 Android SAF / iOS
    /// security-scoped URL 都不需要 Core 支持）。
    /// </summary>
    /// <param name="destination">用户选择的目标（iOS: security-scoped URL；Android: SAF URI）。</param>
    /// <param name="masterPassword">临时包裹 header 的用户主密码（必须 ≥ 8，且不能等于设备密钥）。</param>
    /// <param name="backupPassword">.apexbak 自身的加密口令（与 Core 同一规则：非空白、≥ 8）。</param>
    /// <param name="counts">与 <see cref="WorkspaceBackup.Export"/> 一致；<c>Keys</c> 必须与实际
    /// <c>ssh-keys.apx</c> 是否为空一致（WorkspaceBackup.cs:59）。</param>
    public async Task<ExportResult> ExportAsync(IFileDestination destination, string? masterPassword,
        string backupPassword, BackupSummary counts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(counts);

        // ── 0) 全部前置校验在改动任何文件之前 ─────────────────────────────────────
        VaultCredential master;
        try { master = VaultCredential.Master(masterPassword); }
        catch (MobileVaultRuleException error) { return new(false, RollbackOutcome.NotNeeded, error.Message); }

        if (session.Current.Kind == VaultCredentialKind.DeviceSecret && master.Matches(session.Current))
            return new(false, RollbackOutcome.NotNeeded,
                "临时主密码不能与设备密钥相同：否则无法区分切换是否成功，也无法切回。");

        if (string.IsNullOrWhiteSpace(backupPassword) || backupPassword.Length < 8)
            return new(false, RollbackOutcome.NotNeeded, "备份密码至少需要 8 个字符。");

        // 导出前置：workspace.key / connections.apx / ssh-credentials.apx 必须齐全（F4）。
        string missing = FindMissingSlot();
        if (missing.Length != 0)
            return new(false, RollbackOutcome.NotNeeded,
                $"工作区文件不完整（缺少 {missing}），无法导出。请先正常进入一次工作区或从备份恢复。");

        // 目标扩展名由 Core 校验，staging 生成的名字必须已经带 .apexbak
        string archivePath;
        try { archivePath = await staging.ReserveAsync(".apexbak", cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or StagingException)
        { return new(false, RollbackOutcome.NotNeeded, error.Message); }

        bool switched = false;
        bool restored = false;
        PendingKeySwitch.Begin(pendingMarkerPath, "archive-export");
        try
        {
            // ── 1) 切成用户主密码（2 次 PBKDF2，必须离开 UI 线程）──────────────────
            await Task.Run(() => session.ReWrap(master), cancellationToken).ConfigureAwait(false);
            switched = true;

            // ── 2) 导出到 staging（1 次 PBKDF2）────────────────────────────────────
            await Task.Run(() => writer.Export(session.DirectoryPath, archivePath, backupPassword, counts),
                cancellationToken).ConfigureAwait(false);

            // ── 3) 切回设备密钥（若会话本来就是主密码模式，则无需切回）────────────
            if (session.DeviceCredentialOrNull() is { } device && !device.Matches(session.Current))
                await Task.Run(() => session.ReWrap(device), cancellationToken).ConfigureAwait(false);
            restored = true;

            // ── 4) 交付到用户位置（失败也可重试，staging 文件此时仍完整）────────────
            await staging.CommitAsync(destination, archivePath, cancellationToken).ConfigureAwait(false);
            PendingKeySwitch.Clear(pendingMarkerPath);
            return new(true, RollbackOutcome.NotNeeded, null);
        }
        catch (OperationCanceledException)
        {
            // 取消也必须回滚：header 不能停在「临时主密码」状态。
            await RollBackAsync(switched, master, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            var rollback = await RollBackAsync(switched, master, CancellationToken.None).ConfigureAwait(false);
            string message = rollback is RollbackOutcome.Restored or RollbackOutcome.AlreadyRestored or RollbackOutcome.NotNeeded
                ? $"导出失败：{error.Message}（工作区仍由设备密钥保护）"
                : $"导出失败且未能自动恢复：{error.Message}（当前 Header 状态：{rollback}）。请重新输入主密码解锁。";
            return new(false, rollback, message);
        }
        finally
        {
            staging.Release(archivePath);
            if (restored) PendingKeySwitch.Clear(pendingMarkerPath);
        }
    }

    /// <summary>
    /// 回滚到设备密钥。分三种情况，**全部以只读探测开头**，不猜状态。
    /// </summary>
    private async Task<RollbackOutcome> RollBackAsync(bool switched, VaultCredential master,
        CancellationToken cancellationToken)
    {
        if (!switched) return RollbackOutcome.NotNeeded;

        var device = session.DeviceCredentialOrNull();
        if (device is null)
        {
            // 极端情况：会话来自主密码模式，本来就没有设备密钥可切回。
            // 此时 header 停在 master，正是用户预期的状态 → 只需清标记。
            if (session.Current.Kind == VaultCredentialKind.MasterPassword)
            {
                PendingKeySwitch.Clear(pendingMarkerPath);
                return RollbackOutcome.NotNeeded;
            }
            return RollbackOutcome.Unrecoverable;
        }

        try
        {
            await Task.Run(() => session.ReWrap(device), cancellationToken).ConfigureAwait(false);
            PendingKeySwitch.Clear(pendingMarkerPath);
            return RollbackOutcome.Restored;
        }
        catch (Exception)
        {
            // 第一次切回失败：用只读探测确定 header 现在由谁包裹。
            var state = VaultKeyStateDetector.Detect(session.DirectoryPath, device, master);
            switch (state)
            {
                case VaultKeyState.DeviceSecret:
                    PendingKeySwitch.Clear(pendingMarkerPath);
                    return RollbackOutcome.AlreadyRestored;

                case VaultKeyState.UserPassword:
                    // header 仍是主密码（例如上一次 ReWrap 的 ChangePassword 抛在 File.Move 之前）。
                    // 用 master 重新开一个 probe 再切一次；成功与否都只影响 header，不动数据。
                    try
                    {
                        using (var probe = MobileVaultGuard.Open(session.DirectoryPath, master))
                            MobileVaultGuard.ChangePassword(probe, session.DirectoryPath, device);

                        // 新 header 已就位；当前 session 的 data key 未变（ChangePassword 只重包 key）。
                        // 但 session.Current 仍是 master，需要纠正，否则后续导出会再次误判。
                        session.AdoptKeptKey(device);
                        PendingKeySwitch.Clear(pendingMarkerPath);
                        return RollbackOutcome.RestoredViaReopen;
                    }
                    catch (Exception)
                    {
                        return RollbackOutcome.Unrecoverable;
                    }

                case VaultKeyState.Unprotected:
                case VaultKeyState.Unknown:
                default:
                    return RollbackOutcome.Unrecoverable;
            }
        }
    }

    private string FindMissingSlot()
    {
        string[] required = [PortableVault.HeaderFile, "connections.apx", "ssh-credentials.apx"];
        foreach (var name in required)
        {
            var path = Path.Combine(session.DirectoryPath, name);
            if (!File.Exists(path) || new FileInfo(path).Length == 0) return name;
        }
        return string.Empty;
    }
}
