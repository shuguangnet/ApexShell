// src/MobileSecurity/Workspace/WorkspaceGateService.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum GateState
{
    /// <summary>没有工作区，且本机也没有设备密钥 → 显示「新建工作区」。</summary>
    NeedsSetup,
    /// <summary>设备密钥不可用/不匹配 → 输入主密码（**绝不重建**）。</summary>
    NeedsMasterPassword,
    /// <summary>APXOPEN1 / header 损坏 / 目录不完整 → 引导恢复或清理。</summary>
    NeedsRecovery,
    /// <summary>就绪。</summary>
    Ready,
}

/// <summary>冷启动自愈的结果，用于在解锁页顶部给用户一句实话。</summary>
public sealed record GateRecovery(RecoveryOutcome Outcome, string? Parked, string Message);

public sealed record GateResult(
    GateState State,
    VaultSession? Session,
    WorkspaceComposition? Composition,
    Workspace? Workspace,
    string Message,
    GateRecovery? Recovery = null);

/// <summary>
/// 启动编排：目录自愈 → 解锁 → 组合根 → 加载工作区。把 T3 的 `VaultService` 与
/// `WorkspaceBootstrap` 串起来，并保证「先恢复目录、再解锁」的顺序：
/// <para>
/// 若上次导入在「旧 Data 已改名、新 Data 未就位」之间崩溃，必须先由
/// <see cref="RestoreJournal.Recover"/> 把目录恢复成一个完整工作区，
/// 否则 <c>VaultService.OpenAsync</c> 会因为 <c>workspace.key</c> 缺失而返回 NeedsRecovery（误导性文案）。
/// </para>
/// </summary>
public sealed class WorkspaceGateService
{
    private readonly WorkspaceLayout layout;
    private readonly IWorkspaceFileSystem fs;
    private readonly VaultService vaultService;
    private readonly IKeyProtector protector;

    public WorkspaceGateService(WorkspaceLayout layout, IWorkspaceFileSystem fs, VaultService vaultService,
        IKeyProtector protector)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(vaultService);
        ArgumentNullException.ThrowIfNull(protector);
        this.layout = layout;
        this.fs = fs;
        this.vaultService = vaultService;
        this.protector = protector;
    }

    /// <summary>启动第一步（必须在解锁页出现之前调用，纯文件系统、无秘密）。</summary>
    public GateRecovery? RecoverDirectories()
    {
        var outcome = RestoreJournal.Recover(fs, layout);
        if (outcome.Outcome == RecoveryOutcome.Nothing) return null;
        return new GateRecovery(outcome.Outcome, outcome.Parked, outcome.Message);
    }

    /// <summary>尝试免输入解锁（设备密钥 / 生物识别）。</summary>
    public async Task<GateResult> OpenAsync(bool allowBiometric, CancellationToken cancellationToken)
    {
        var recovery = RecoverDirectories();
        var result = await vaultService.OpenAsync(allowBiometric, cancellationToken).ConfigureAwait(false);
        return await WrapAsync(result, recovery, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>用户输入主密码解锁；成功后受控重绑定设备密钥（T3 §2.10 的既有语义）。</summary>
    public async Task<GateResult> OpenWithMasterAsync(string masterPassword, bool rebindDeviceSecret,
        CancellationToken cancellationToken)
    {
        var recovery = RecoverDirectories();
        var result = await vaultService.OpenWithMasterAsync(masterPassword, rebindDeviceSecret, cancellationToken)
            .ConfigureAwait(false);
        return await WrapAsync(result, recovery, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 首次创建。默认「设备密钥 + 可选主密码」两条路都不落明文（T3 §2.9）。
    /// <para>
    /// <b>设备的提交顺序与失败回滚</b>（这是本方法最容易被写错的地方）：
    /// <list type="number">
    /// <item><c>WorkspaceBootstrap.CreateAsync</c> 已经用刚生成的 <c>device</c> 包好了 header 并落了盘。</item>
    /// <item>接着才把 <c>device</c> 写进 Keychain/Keystore。**这一步失败必须回滚删除刚建好的 Data**：
    ///       否则那个工作区由一把既不在存储、也没告诉用户的随机密钥包裹着——永远打不开的死目录；
    ///       而且下次启动会看到「有 workspace.key 但设备密钥缺失」→ NeedsMasterPassword，用户输任何密码都不对。</item>
    /// <item>回滚顺序：先 <c>Session.Dispose()</c>（释放 vault 与文件句柄），再删目录，再抛。
    ///       删除失败不掩盖原异常（保留现场供诊断，并在异常里带上 Data 路径）。</item>
    /// </list>
    /// </para>
    /// </summary>
    public async Task<GateResult> SetupAsync(string? masterPassword, CancellationToken cancellationToken)
    {
        VaultCredential credential;
        DeviceSecret? device = null;
        if (string.IsNullOrEmpty(masterPassword))
        {
            device = DeviceSecret.Generate();
            credential = VaultCredential.Device(device);
        }
        else
        {
            credential = VaultCredential.Master(masterPassword);
        }

        var created = await WorkspaceBootstrap.CreateAsync(layout.Data, credential, seed: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (device is not null)
        {
            try
            {
                // 顺序：header 已经由 Create 写好（设备密钥包裹），这里再写入安全存储。
                // 反过来的最坏情况是「存储有密钥、header 是主密码」→ 多绕一次解锁，但数据仍可打开；
                // 而本顺序失败时必须回滚（见 try/catch）。
                await protector.SaveAsync(VaultService.DeviceSecretName, device.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 死目录防护：这把 device 只存在于当前栈上，没进存储也不能交给用户。
                created.Session.Dispose();
                bool removed = TryDeleteFreshWorkspace();
                throw new IOException(removed
                    ? "无法把设备密钥写入系统安全存储，已撤销本次创建工作区。请重试，或改用主密码创建。"
                    : $"无法把设备密钥写入系统安全存储，且自动清理失败。请不要继续使用，工作区位于 {layout.Data}。");
            }
        }
        return await WrapAsync(new UnlockResult(UnlockOutcome.Unlocked, created.Session, "已创建工作区。"),
            recovery: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 只删除「刚刚创建、用户尚未看到任何数据」的 Data。
    /// 刻意不用 <c>recursive: false</c>：此时目录里有 workspace.key/connections.apx/ssh-credentials.apx 三个文件，
    /// 非递归删除会直接抛。删除失败返回 false（保留现场，不掩盖原异常）。
    /// </summary>
    private bool TryDeleteFreshWorkspace()
    {
        try
        {
            if (fs.DirectoryExists(layout.Data)) fs.DeleteDirectory(layout.Data, recursive: true);
            RestoreJournal.Clear(fs, layout.JournalPath);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<GateResult> WrapAsync(UnlockResult result, GateRecovery? recovery, CancellationToken cancellationToken)
    {
        if (result.Session is not { } session)
        {
            var state = result.Outcome switch
            {
                UnlockOutcome.NotInitialized => GateState.NeedsSetup,
                UnlockOutcome.NeedsMasterPassword => GateState.NeedsMasterPassword,
                _ => GateState.NeedsRecovery,
            };
            return new(state, null, null, null, result.Message, recovery);
        }

        // 组合根 + 加载。注意：Load 内部会做 30 天过期与 relative path 还原（Workspace.cs:149-168）。
        var composition = session.Composition;
        Workspace workspace;
        try
        {
            workspace = await Task.Run(composition.LoadWorkspace, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            session.Dispose();
            return new(GateState.NeedsRecovery, null, null, null,
                $"工作区文件不完整或版本不受支持：{error.Message}", recovery);
        }

        // 成功后：清理多余的历史备份（只保留最近 1 个 .old-*；.failed-* 保留 7 天）。
        TryTrimHistory();

        return new(GateState.Ready, session, composition, workspace, result.Message, recovery);
    }

    private void TryTrimHistory()
    {
        try
        {
            RestoreJournal.TrimParked(fs, layout, keep: 1);
            RestoreJournal.TrimFailed(fs, layout, olderThan: TimeSpan.FromDays(7));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响使用：下次解锁还会再试。
        }
    }
}
