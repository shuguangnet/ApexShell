// src/MobileSecurity/Workspace/WorkspaceRestoreService.cs（新增）
using System.Security.Cryptography;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public sealed record BackupPreview(BackupSummary Summary, DateTimeOffset Created, bool ProtectedWorkspace, string FileName)
{
    public string Describe() =>
        $"{Summary.Servers} 连接 · {Summary.Groups} 分组 · {Summary.Commands} 命令 · {Summary.Keys} 私钥";
}

public enum RestoreOutcome
{
    Previewed,
    Installed,
    RolledBack,
    Failed,
    Unrecoverable,
}

public sealed record RestoreResult(RestoreOutcome Outcome, string? ParkedPath, string? Message);

/// <summary>
/// 导入请求。三个口令各司其职（这是用户最容易混淆的地方，UI 必须分开说明）：
/// <list type="bullet">
/// <item><see cref="BackupPassword"/>：解开 <c>.apexbak</c> 自身（桌面导出时设置的那个）。</item>
/// <item><see cref="HeaderPassword"/>：解开备份里 <c>workspace.key</c>（＝桌面当时的**原工作区主密码**）。</item>
/// <item><see cref="NewMasterPassword"/>：仅当备份来自「桌面未设主密码」（APXOPEN1）时，为它设置的新主密码。</item>
/// </list>
/// </summary>
public sealed record RestoreRequest(string BackupPassword, string? HeaderPassword, string? NewMasterPassword);

/// <summary>
/// `.apexbak` 导入恢复。与 T3 的 <see cref="WorkspaceArchiveService"/>（只负责导出）**互不修改**，
/// 但共用同一批原语：<see cref="IFileStaging"/>（用户选择位置的中转）、<see cref="MobileVaultGuard"/>、
/// <see cref="WorkspaceBackup"/>、<see cref="WorkspaceStore"/>。
/// </summary>
public sealed class WorkspaceRestoreService
{
    private static readonly string[] RequiredFiles =
        [PortableVault.HeaderFile, "connections.apx", "ssh-credentials.apx"];

    private readonly WorkspaceLayout layout;
    private readonly IWorkspaceFileSystem fs;
    private readonly IFileStaging staging;
    private readonly Func<string, string, WorkspaceBackup> openBackup;
    private readonly WorkspaceRestoreTransaction transaction;

    private string? stagedPath;
    private BackupPreview? preview;

    public WorkspaceRestoreService(WorkspaceLayout layout, IWorkspaceFileSystem fs, IFileStaging staging,
        Func<string, string, WorkspaceBackup>? openBackup = null, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(staging);
        this.layout = layout;
        this.fs = fs;
        this.staging = staging;
        this.openBackup = openBackup ?? WorkspaceBackup.Open;
        transaction = new WorkspaceRestoreTransaction(layout, fs, clock);
    }

    public BackupPreview? Preview => preview;

    /// <summary>
    /// 第一步：把用户选择的文件复制到 App 私有暂存（Android SAF / iOS security-scoped 都只在这里出现一次），
    /// 然后用备份密码解出一个**只含元数据**的预览。不写工作区目录。
    /// </summary>
    public async Task<BackupPreview> PreviewAsync(IFileSource source, string backupPassword, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(backupPassword) || backupPassword.Length < 8)
            throw new ArgumentException("备份密码至少需要 8 个字符。");
        if (stagedPath is not null) Cancel();

        var staged = await staging.StageAsync(source, cancellationToken).ConfigureAwait(false);
        stagedPath = staged.Path;
        try
        {
            // PBKDF2-SHA256 600k（WorkspaceBackup.Derive）必须离开 UI 线程。
            using var backup = await Task.Run(() => openBackup(staged.Path, backupPassword), cancellationToken)
                .ConfigureAwait(false);
            preview = new BackupPreview(backup.Summary, backup.Created, backup.ProtectedWorkspace, source.DisplayName);
            return preview;
        }
        catch
        {
            Cancel();
            throw;
        }
    }

    /// <summary>
    /// 第二步：解包到 <c>.incoming-*</c> → 校验（三文件 + header + 解锁 + Load）→ 原子切换。
    /// <para>失败时保证：<c>Data</c> 与调用前字节相同（除非返回 <see cref="RestoreOutcome.Unrecoverable"/>）。</para>
    /// </summary>
    public async Task<RestoreResult> ImportAsync(RestoreRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (stagedPath is null || preview is null)
            return new(RestoreOutcome.Failed, null, "请先选择并验证备份文件。");
        if (string.IsNullOrWhiteSpace(request.BackupPassword) || request.BackupPassword.Length < 8)
            return new(RestoreOutcome.Failed, null, "备份密码至少需要 8 个字符。");
        if (!preview.ProtectedWorkspace && string.IsNullOrEmpty(request.NewMasterPassword))
            return new(RestoreOutcome.Failed, null, "该备份来自未设置主密码的桌面工作区，导入前需要为它设置主密码。");
        if (preview.ProtectedWorkspace && string.IsNullOrEmpty(request.HeaderPassword))
            return new(RestoreOutcome.Failed, null, "请输入该备份的原工作区主密码。");

        string incoming = layout.NewIncoming();
        string backupPassword = request.BackupPassword;
        string staged = stagedPath;
        try
        {
            using (var backup = await Task.Run(() => openBackup(staged, backupPassword), cancellationToken)
                       .ConfigureAwait(false))
            {
                await Task.Run(() => backup.RestoreNew(incoming), cancellationToken).ConfigureAwait(false);
            }

            await VerifyAsync(incoming, request, cancellationToken).ConfigureAwait(false);

            var installed = transaction.Install(incoming, preview.FileName);
            if (installed.Stage is RestoreStage.Installed)
            {
                // 切换成功后暂存文件已无用；保留 preview 供 UI 展示「导入了哪个文件」。
                staging.Release(staged);
                stagedPath = null;
                return new(RestoreOutcome.Installed, installed.ParkedPath,
                    installed.ParkedPath is null
                        ? "导入完成。"
                        : "导入完成。旧工作区已保留，可在设置中回退。");
            }

            return installed.Stage switch
            {
                RestoreStage.RolledBack => new(RestoreOutcome.RolledBack, installed.ParkedPath, installed.Message),
                RestoreStage.Unrecoverable => new(RestoreOutcome.Unrecoverable, installed.ParkedPath, installed.Message),
                _ => new(RestoreOutcome.Failed, installed.ParkedPath, installed.Message),
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or CryptographicException
                                          or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                          or MobileVaultRuleException)
        {
            TryDelete(incoming);
            return new(RestoreOutcome.Failed, null, error.Message);
        }
    }

    /// <summary>「回退到导入前的工作区」。成功后调用方必须重新走 <see cref="WorkspaceGateService"/>。</summary>
    public RestoreResult RollbackInstalled(string parkedPath)
    {
        if (string.IsNullOrWhiteSpace(parkedPath)) return new(RestoreOutcome.Failed, null, "找不到可回退的旧工作区。");
        var result = transaction.Rollback(parkedPath);
        return result.Stage switch
        {
            RestoreStage.Installed => new(RestoreOutcome.Installed, result.ParkedPath, result.Message),
            RestoreStage.Unrecoverable => new(RestoreOutcome.Unrecoverable, result.ParkedPath, result.Message),
            _ => new(RestoreOutcome.Failed, result.ParkedPath, result.Message),
        };
    }

    /// <summary>用户取消：释放暂存（幂等）。</summary>
    public void Cancel()
    {
        preview = null;
        if (stagedPath is { } path)
        {
            staging.Release(path);
            stagedPath = null;
        }
    }

    /// <summary>
    /// 校验 incoming。四道关卡，任一失败都会让调用方删除 incoming（Data 从未被触碰）：
    /// <list type="number">
    /// <item>三个必需文件存在且非空（与桌面 <c>WorkspaceSelection.Available</c> 同口径）；</item>
    /// <item>header 可识别（Missing/Corrupt 直接拒绝）；</item>
    /// <item>能解锁（APXOPEN1 先做一次性迁移，再用新主密码打开）；</item>
    /// <item><c>WorkspaceStore.Load()</c> 能完整解析（结构 + 解密 + 30 天过期）。</item>
    /// </list>
    /// </summary>
    private async Task VerifyAsync(string directory, RestoreRequest request, CancellationToken cancellationToken)
    {
        foreach (string name in RequiredFiles)
        {
            var path = Path.Combine(directory, name);
            if (!fs.FileExists(path) || new FileInfo(path).Length == 0)
                throw new InvalidDataException($"备份缺少或损坏 {name}，无法导入。");
        }

        var kind = VaultHeaderInspector.Inspect(directory);
        if (kind is VaultHeaderKind.Missing or VaultHeaderKind.Corrupt)
            throw new InvalidDataException("备份中的 workspace.key 已损坏或版本不受支持。");

        // ⚠ 必须在升级前记住「原来是不是 APXOPEN1」。升级后 Inspect 会变成 Protected，
        // 若用升级后的 kind 去选密码，APXOPEN1 场景会错取 request.HeaderPassword（它是 null），
        // 导致 VaultCredential.Master(null) 必抛，连「设置新主密码后导入」也会失败。
        bool wasUnprotected = kind == VaultHeaderKind.Unprotected;
        if (wasUnprotected)
        {
            // 只改 header（数据字节不动），必须在切换前完成，否则切换后将无法解锁。
            UnprotectedWorkspaceMigration.Protect(directory, request.NewMasterPassword!);
            if (VaultHeaderInspector.Inspect(directory) != VaultHeaderKind.Protected)
                throw new InvalidDataException("备份的 workspace.key 未能升级为受保护格式。");
        }

        string password = wasUnprotected ? request.NewMasterPassword! : request.HeaderPassword!;
        VaultCredential credential;
        try { credential = VaultCredential.Master(password); }
        catch (MobileVaultRuleException error) { throw new InvalidDataException(error.Message, error); }

        await Task.Run(() =>
        {
            using var vault = MobileVaultGuard.Open(directory, credential);
            var workspace = new WorkspaceStore(directory, vault).Load();
            _ = workspace.Servers.Count;   // 触发完整反序列化；未知枚举值会在这里抛 JsonException
        }, cancellationToken).ConfigureAwait(false);
    }

    private void TryDelete(string path)
    {
        try { if (fs.DirectoryExists(path)) fs.DeleteDirectory(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
