// src/MobileSecurity/Terminal/MobileHostKeyPolicy.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 主机指纹确认的 UI 接缝（T6 实现）。与桌面 <c>Dialogs.ConfirmHostKey</c> 同语义：
/// <see cref="HostKeyDecision.Once"/> 表示本次信任但不落盘。
/// <para>
/// <c>previousFingerprint</c> 是 <see cref="HostPins.Get"/> 的磁盘值（Core 传入），
/// 为 null 表示"从未固定过"。三态返回给 Core 的 <c>VerifyInteractive</c>，
/// 由它在文件锁内做原子写入与并发校验（<c>HostPins.cs:54-63</c>）。
/// </para>
/// </summary>
public interface ITerminalHostKeyPrompt
{
    HostKeyDecision Confirm(HostIdentity identity, string? previousFingerprint, CancellationToken token);
}

/// <summary>
/// 移动端指纹策略：**纯透传**。落盘、Once 语义、指纹变化的原子覆盖全部由
/// Core 的 <c>SshTransport.ConnectAsync</c> → <c>HostPins.VerifyInteractive</c> 完成，
/// 本类不持有 <see cref="HostPins"/>，从结构上杜绝"在回调内删写 pin"。
/// <para>
/// 该回调运行在 SSH.NET 的传输线程上（<c>SshTransport.cs:114-127</c>）。
/// <see cref="ITerminalHostKeyPrompt.Confirm"/> 的实现**必须**同步等待 UI（桌面是
/// <c>Dispatcher.InvokeAsync(...).GetAwaiter().GetResult()</c>），因此调用方禁止在 UI 线程上用
/// <c>.Result/.Wait()</c> 阻塞 <c>ConnectAsync</c>；全链路 async/await 时 UI 线程在等待期间是空闲的。
/// </para>
/// </summary>
public sealed class MobileHostKeyPolicy(ITerminalHostKeyPrompt prompt)
{
    public HostKeyDecision Decide(HostIdentity identity, string? previousFingerprint, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (token.IsCancellationRequested) return HostKeyDecision.Cancel;
        HostKeyDecision decision = prompt.Confirm(identity, previousFingerprint, token);
        // 用户确认期间被取消（例如页面关闭）：无论 UI 返回什么，都不再信任。
        return token.IsCancellationRequested ? HostKeyDecision.Cancel : decision;
    }
}
