// src/MobileSecurity/Resilience/DisconnectClassifier.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security.Resilience;

/// <summary>
/// 断线分类器。输入是"T5 控制器保存的异常 + 调用方上下文"，输出是 <see cref="DisconnectCause"/>。
/// <para>
/// <b>为什么认证失败用类型名而不是 <c>is SshAuthenticationException</c></b>：
/// <c>SshTransport.LoginKey</c> 确实会抛 <c>Renci.SshNet.Common.SshAuthenticationException</c>
/// （<c>SshTransport.cs:141-143</c>），但那需要本层直接引用 SSH.NET。改成"可注入谓词 + 默认按
/// <c>FullName</c> 匹配"有两个好处：测试可以注入确定性谓词；将来 SSH.NET 改类型名时，
/// 最坏结果是退化成 <see cref="DisconnectCause.Unknown"/>（不自动重连），而不是误判成可重连。
/// </para>
/// <para>
/// <b>顺序不可调整</b>：<c>HostPinException : IOException</c>（<c>HostPins.cs:12</c>），
/// 如果先做 <c>is IOException → NetworkDrop</c>，指纹变化就会被当成弱网自动重连 —— 这是安全事故。
/// </para>
/// </summary>
public sealed class DisconnectClassifier
{
    private readonly Func<Exception, bool> isAuthenticationFailure;

    public DisconnectClassifier(Func<Exception, bool>? isAuthenticationFailure = null) =>
        this.isAuthenticationFailure = isAuthenticationFailure ?? DefaultAuthenticationFailure;

    /// <summary>
    /// 默认的认证失败判定。只匹配**已核实**的 SSH.NET 类型名；其余一律不猜。
    /// 出处：<c>SshTransport.cs:141-143</c> 抛 <c>SshAuthenticationException</c>。
    /// </summary>
    public static bool DefaultAuthenticationFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        string? name = error.GetType().FullName;
        return name is "Renci.SshNet.Common.SshAuthenticationException"
            or "Renci.SshNet.Common.SshPassPhraseNullOrEmptyException";
    }

    /// <summary>
    /// 是否网络类错误。字符串匹配 SSH.NET 的真实类型（不引入编译依赖）；<c>SshException</c>
    /// 在 <c>SshTransport.cs:143</c> 出现过，是基类，放最后。
    /// </summary>
    private static bool IsNetworkFailure(Exception error)
    {
        if (error is TimeoutException or System.Net.Sockets.SocketException or IOException) return true;
        return error.GetType().FullName is "Renci.SshNet.Common.SshConnectionException"
            or "Renci.SshNet.Common.SshOperationTimeoutException"
            or "Renci.SshNet.Common.SshException";
    }

    /// <summary>
    /// 分类。<paramref name="error"/> 允许为 <c>null</c>（正常结束/纯平台事件）。
    /// </summary>
    public DisconnectCause Classify(Exception? error, DisconnectContext context)
    {
        // 1) 用户主动：任何异常都不改变"不要重连"。
        if (context.UserRequested) return DisconnectCause.UserClosed;

        // 2) 指纹变化优先于一切（含凭据缺失）：必须人工核对，绝不自动重连。
        if (error is HostPinException) return DisconnectCause.HostKeyMismatch;

        // 3) 凭据已不可用：重试一定失败，且会累加服务器侧失败计数。
        if (!context.CredentialAvailable) return DisconnectCause.AuthOrCredentialMissing;

        // 4) token 取消：页面销毁/标签切换，不是网络问题。
        if (error is OperationCanceledException) return DisconnectCause.Canceled;

        // 5) 认证失败（SSH.NET 类型名匹配，可注入替身）。
        if (error is not null && isAuthenticationFailure(error)) return DisconnectCause.AuthOrCredentialMissing;

        // 6) 网络类异常：唯一可自动重连的分支。
        if (error is not null && IsNetworkFailure(error)) return DisconnectCause.NetworkDrop;

        // 7) 平台已判定离线，即使异常被 Core 吞掉（ReadAsync 的 catch 会把断线异常吃掉，
        //    SshTransport.cs:338-340）也按弱网处理。
        if (context.NetworkInterrupted) return DisconnectCause.NetworkDrop;

        // 8) 正常结束（ReadAsync 读到 0 字节）。
        if (error is null && context.SessionEndedNormally) return DisconnectCause.SessionEnded;

        return DisconnectCause.Unknown;
    }
}
