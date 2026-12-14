// src/Mobile/Features/Workspace/WorkspaceGateViewModel.cs（新增，MAUI 层 · T4 ViewModel 骨架）
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ApexShell.Mobile.Platform.Security;
using ApexShell.Mobile.Security;
using Microsoft.Maui.Controls;

namespace ApexShell.Mobile.Features.Workspace;

/// <summary>
/// 解锁/首次创建/恢复三合一页面的状态绑定。**不自造文案**：
/// 能直接从 T3 <see cref="UnlockResult.Message"/> / <see cref="GateResult.Message"/> 拿到的就不重写；
/// 只有本页自己的校验（两次密码不一致）才新增。
/// </summary>
public sealed class WorkspaceGateViewModel : INotifyPropertyChanged
{
    private readonly WorkspaceGateService gate;
    private GateState state = GateState.NeedsSetup;
    private string message = string.Empty;
    private GateRecovery? recovery;
    private string masterPassword = string.Empty;
    private string confirmPassword = string.Empty;
    private bool rebindDeviceSecret = true;
    private bool enableBiometric = true;
    private bool busy;

    public WorkspaceGateViewModel(WorkspaceGateService gate)
    {
        this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
        UnlockCommand = new Command(async () => await UnlockWithPasswordAsync(CancellationToken.None), () => !busy);
        CreateCommand = new Command(async () => await CreateAsync(CancellationToken.None), () => !busy);
        RetryCommand = new Command(async () => await InitializeAsync(CancellationToken.None), () => !busy);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>就绪时触发。订阅方负责接管 session（退出时必须 Dispose）。</summary>
    public event EventHandler<GateResult>? Ready;

    public ICommand UnlockCommand { get; }
    public ICommand CreateCommand { get; }
    public ICommand RetryCommand { get; }

    public GateState State { get => state; private set { if (Set(ref state, value)) RaiseAllStateFlags(); } }
    public string Message { get => message; private set => Set(ref message, value); }
    public GateRecovery? Recovery { get => recovery; private set => Set(ref recovery, value); }
    public bool Busy { get => busy; private set { if (!Set(ref busy, value)) return; RequeryCommands(); } }

    public string MasterPassword { get => masterPassword; set => Set(ref masterPassword, value); }
    public string ConfirmPassword { get => confirmPassword; set => Set(ref confirmPassword, value); }
    public bool RebindDeviceSecret { get => rebindDeviceSecret; set => Set(ref rebindDeviceSecret, value); }
    public bool EnableBiometric { get => enableBiometric; set => Set(ref enableBiometric, value); }

    public bool NeedsSetup => State == GateState.NeedsSetup;
    public bool NeedsMasterPassword => State == GateState.NeedsMasterPassword;
    public bool NeedsRecovery => State == GateState.NeedsRecovery;
    public bool IsReady => State == GateState.Ready;
    public bool HasRecoveryNotice => Recovery is not null;
    public string RecoveryNotice => Recovery?.Message ?? string.Empty;

    /// <summary>启动时的免输入尝试（生物识别失败会落到 NeedsMasterPassword，由 T3 的文案说明原因）。</summary>
    public Task InitializeAsync(CancellationToken cancellationToken) =>
        RunAsync(() => gate.OpenAsync(EnableBiometric, cancellationToken));

    /// <summary>主密码解锁。成功后会按 <see cref="RebindDeviceSecret"/> 受控重绑设备密钥（T3 §2.10）。</summary>
    public Task UnlockWithPasswordAsync(CancellationToken cancellationToken)
    {
        if (MasterPassword.Length < 8)
        {
            Message = MobileStrings.T("主密码至少需要 8 个字符。");
            return Task.CompletedTask;
        }
        return RunAsync(() => gate.OpenWithMasterAsync(MasterPassword, RebindDeviceSecret, cancellationToken));
    }

    /// <summary>首次创建。两个分支都由 UI 显式选择，不存在「默认悄悄用设备密钥」的隐式路径。</summary>
    public Task CreateAsync(CancellationToken cancellationToken)
    {
        if (MasterPassword.Length == 0) return RunAsync(() => gate.SetupAsync(masterPassword: null, cancellationToken));
        if (MasterPassword.Length < 8)
        {
            Message = MobileStrings.T("主密码至少需要 8 个字符。");
            return Task.CompletedTask;
        }
        if (!string.Equals(MasterPassword, ConfirmPassword, StringComparison.Ordinal))
        {
            Message = MobileStrings.T("两次输入的密码不一致。");
            return Task.CompletedTask;
        }
        return RunAsync(() => gate.SetupAsync(MasterPassword, cancellationToken));
    }

    private async Task RunAsync(Func<Task<GateResult>> action)
    {
        if (Busy) return;
        Busy = true;
        Message = string.Empty;
        try
        {
            var result = await action().ConfigureAwait(true);   // 必须回 UI 线程更新绑定
            State = result.State;
            Message = result.Message;
            if (result.Recovery is not null) Recovery = result.Recovery;
            if (result.State == GateState.Ready && result.Session is not null)
            {
                WorkspaceCompositionHolder.Set(result.Composition ?? result.Session.Composition);
                Ready?.Invoke(this, result);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or InvalidOperationException or ArgumentException)
        {
            // 不把异常类型暴露给用户；Message 来自 Core/T3 的中文原文。
            State = GateState.NeedsRecovery;
            Message = error.Message;
        }
        finally
        {
            // 口令不在内存里多留一秒（字符串不可变，无法真正清零，但可缩短生命周期）。
            MasterPassword = string.Empty;
            ConfirmPassword = string.Empty;
            Busy = false;
        }
    }

    private void RequeryCommands()
    {
        foreach (var command in new[] { UnlockCommand, CreateCommand, RetryCommand })
            if (command is Command maui) maui.ChangeCanExecute();
    }

    private void RaiseAllStateFlags()
    {
        Raise(nameof(NeedsSetup));
        Raise(nameof(NeedsMasterPassword));
        Raise(nameof(NeedsRecovery));
        Raise(nameof(IsReady));
        Raise(nameof(HasRecoveryNotice));
        Raise(nameof(RecoveryNotice));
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
