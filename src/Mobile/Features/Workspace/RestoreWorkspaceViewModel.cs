// src/Mobile/Features/Workspace/RestoreWorkspaceViewModel.cs（新增，MAUI 层 · T4 ViewModel 骨架）
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ApexShell.Mobile.Security;
using Microsoft.Maui.Controls;

namespace ApexShell.Mobile.Features.Workspace;

/// <summary>
/// 导入向导：预览 → 补口令 → 执行 → （必要时）回退。
/// <para>
/// 两个口令的区分是本页最重要的 UX 责任（§3.5.4 <see cref="RestoreRequest"/>）：
/// <list type="bullet">
/// <item><b>备份密码</b>：解开 <c>.apexbak</c>（桌面导出时设置）。</item>
/// <item><b>原工作区主密码</b>：解开备份里的 <c>workspace.key</c>（与备份密码可以不同）。</item>
/// <item><b>新主密码</b>：仅当备份来自「桌面未设主密码」时出现。</item>
/// </list>
/// </para>
/// </summary>
public sealed class RestoreWorkspaceViewModel : INotifyPropertyChanged
{
    private readonly WorkspaceRestoreService service;
    private BackupPreview? preview;
    private string backupPassword = string.Empty;
    private string headerPassword = string.Empty;
    private string newMasterPassword = string.Empty;
    private string confirmNewMasterPassword = string.Empty;
    private string? error;
    private string? parkedPath;
    private bool busy;

    public RestoreWorkspaceViewModel(WorkspaceRestoreService service)
    {
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        ImportCommand = new Command(async () => await ImportAsync(CancellationToken.None), () => CanImport);
        RollbackCommand = new Command(async () => await RollbackAsync(CancellationToken.None), () => !busy && ParkedPath is not null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>导入成功时触发。订阅方必须重新走 <see cref="WorkspaceGateViewModel"/> 解锁（旧 session 已失效）。</summary>
    public event EventHandler<RestoreResult>? Imported;

    public ICommand ImportCommand { get; }
    public ICommand RollbackCommand { get; }

    public BackupPreview? Preview { get => preview; private set { if (Set(ref preview, value)) RaiseAllPreviewFlags(); } }
    public string Summary => Preview?.Describe() ?? string.Empty;
    public string CreatedText => Preview is null ? string.Empty : $"{Preview.Created.LocalDateTime:yyyy-MM-dd HH:mm}";

    /// <summary>备份里的 header 是 APXKEY01 → 需要用户输入桌面当时的主密码。</summary>
    public bool NeedsHeaderPassword => Preview is { ProtectedWorkspace: true };

    /// <summary>备份里的 header 是 APXOPEN1 → 必须为它设一个新主密码（否则移动端永不能打开，§3.4）。</summary>
    public bool NeedsNewMasterPassword => Preview is { ProtectedWorkspace: false };

    public bool HasPreview => Preview is not null;
    public bool CanImport => Preview is not null && !busy;
    public bool Busy { get => busy; private set { if (!Set(ref busy, value)) return; RequeryCommands(); } }

    public string BackupPassword { get => backupPassword; set => Set(ref backupPassword, value); }
    public string HeaderPassword { get => headerPassword; set => Set(ref headerPassword, value); }
    public string NewMasterPassword { get => newMasterPassword; set => Set(ref newMasterPassword, value); }
    public string ConfirmNewMasterPassword { get => confirmNewMasterPassword; set => Set(ref confirmNewMasterPassword, value); }

    public string? Error { get => error; private set => Set(ref error, value); }
    public bool HasError => !string.IsNullOrEmpty(Error);

    /// <summary>导入后旧工作区的路径；非 null 时 UI 显示「回退到导入前」。</summary>
    public string? ParkedPath { get => parkedPath; private set { if (Set(ref parkedPath, value)) RequeryCommands(); } }

    /// <summary>复用桌面已有文案（Dialogs.Backup.cs:74），不新增词条。</summary>
    public string PostImportNotice => MobileStrings.T("打开时仍需输入原工作区主密码。");

    /// <summary>第一步：把平台选中的文件交给服务预览（需要备份密码）。</summary>
    public async Task PreviewAsync(IFileSource source, CancellationToken cancellationToken)
    {
        if (Busy) return;
        Busy = true;
        Error = null;
        try
        {
            Preview = await service.PreviewAsync(source, BackupPassword, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException
                                                  or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Error = exception.Message;
            Preview = null;
        }
        finally { Busy = false; }
    }

    /// <summary>第二步：执行导入。失败时 <see cref="Error"/> 直接展示 Core/服务的中文原文。</summary>
    public async Task ImportAsync(CancellationToken cancellationToken)
    {
        if (!CanImport) return;
        if (NeedsNewMasterPassword)
        {
            if (NewMasterPassword.Length < 8)
            {
                Error = MobileStrings.T("主密码至少需要 8 个字符。");
                return;
            }
            if (!string.Equals(NewMasterPassword, ConfirmNewMasterPassword, StringComparison.Ordinal))
            {
                Error = MobileStrings.T("两次输入的主密码不同。");
                return;
            }
        }
        if (NeedsHeaderPassword && HeaderPassword.Length == 0)
        {
            Error = MobileStrings.T("请输入原工作区的主密码。");
            return;
        }

        Busy = true;
        Error = null;
        try
        {
            var request = new RestoreRequest(BackupPassword,
                NeedsHeaderPassword ? HeaderPassword : null,
                NeedsNewMasterPassword ? NewMasterPassword : null);
            var result = await service.ImportAsync(request, cancellationToken).ConfigureAwait(true);
            ParkedPath = result.ParkedPath;
            if (result.Outcome == RestoreOutcome.Installed)
            {
                Imported?.Invoke(this, result);
            }
            else
            {
                Error = result.Message ?? "导入失败。";
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException
                                                  or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Error = exception.Message;
        }
        finally
        {
            BackupPassword = string.Empty;
            HeaderPassword = string.Empty;
            NewMasterPassword = string.Empty;
            ConfirmNewMasterPassword = string.Empty;
            Busy = false;
        }
    }

    /// <summary>回退到导入前的工作区（仅在 <see cref="ParkedPath"/> 非 null 时可用）。</summary>
    public async Task RollbackAsync(CancellationToken cancellationToken)
    {
        // 先取局部变量：ParkedPath 是属性，编译器不能在 await 后保证非 null。
        if (busy || ParkedPath is not { } parked) return;
        Busy = true;
        try
        {
            var result = await Task.Run(() => service.RollbackInstalled(parked), cancellationToken)
                .ConfigureAwait(true);
            if (result.Outcome == RestoreOutcome.Installed)
            {
                ParkedPath = null;
                Imported?.Invoke(this, result);
            }
            else Error = result.Message ?? "回退失败。";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error = exception.Message;
        }
        finally { Busy = false; }
    }

    public void Cancel() => service.Cancel();

    private void RequeryCommands()
    {
        if (ImportCommand is Command import) import.ChangeCanExecute();
        if (RollbackCommand is Command rollback) rollback.ChangeCanExecute();
    }

    private void RaiseAllPreviewFlags()
    {
        Raise(nameof(Summary));
        Raise(nameof(CreatedText));
        Raise(nameof(NeedsHeaderPassword));
        Raise(nameof(NeedsNewMasterPassword));
        Raise(nameof(HasPreview));
        Raise(nameof(CanImport));
        RequeryCommands();
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(property);
        return true;
    }

    private void Raise(string? property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
