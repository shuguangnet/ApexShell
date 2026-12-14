// tests/MobileResilience/ClassifierChecks.cs（新增）
using ApexShell.Mobile.Security.Resilience;
using SshWorkbench.Core;

internal static class ClassifierChecks
{
    private static readonly HostIdentity Identity = new("example.test", 22, "ssh-ed25519", "SHA256:new");
    private static readonly DisconnectContext Default = DisconnectContext.Default;

    internal static void Run()
    {
        var classifier = new DisconnectClassifier(error => error is FakeAuthFailure);

        // 1) 弱网：唯一可自动重连的分支
        Harness.Equal(DisconnectCause.NetworkDrop,
            classifier.Classify(new IOException("connection reset"), Default), "IOException → NetworkDrop");
        Harness.Equal(DisconnectCause.NetworkDrop,
            classifier.Classify(new TimeoutException(), Default), "Timeout → NetworkDrop");
        Harness.Equal(DisconnectCause.NetworkDrop,
            classifier.Classify(new System.Net.Sockets.SocketException(104), Default), "SocketException → NetworkDrop");

        // 2) 认证失败
        Harness.Equal(DisconnectCause.AuthOrCredentialMissing,
            classifier.Classify(new FakeAuthFailure("bad password"), Default), "注入谓词命中 → AuthOrCredentialMissing");

        // 3) 指纹变化必须优先于 IOException（HostPinException : IOException）
        var pin = new HostPinException(Identity, "SHA256:old");
        Harness.Equal(DisconnectCause.HostKeyMismatch,
            classifier.Classify(pin, Default), "HostPinException → HostKeyMismatch（不是 NetworkDrop）");
        Harness.Equal(DisconnectCause.HostKeyMismatch,
            classifier.Classify(pin, new DisconnectContext(false, false, false, false)),
            "凭据也缺失时仍优先报指纹（人工确认优先）");

        // 4) 凭据缺失优先于网络异常
        Harness.Equal(DisconnectCause.AuthOrCredentialMissing,
            classifier.Classify(new IOException("reset"), new DisconnectContext(false, false, false, false)),
            "凭据不可用时 IOException 也归 AuthOrCredentialMissing");

        // 5) 用户主动 / 取消
        Harness.Equal(DisconnectCause.UserClosed,
            classifier.Classify(new IOException("x"), new DisconnectContext(true, true, false, false)),
            "UserRequested → UserClosed");
        Harness.Equal(DisconnectCause.Canceled,
            classifier.Classify(new OperationCanceledException(), Default), "OCE → Canceled");

        // 6) 远端正常结束 ≠ 网络断开（自动重连会让 exit 关不掉）
        Harness.Equal(DisconnectCause.SessionEnded,
            classifier.Classify(null, new DisconnectContext(false, true, true, false)), "正常结束 → SessionEnded");
        Harness.Equal(DisconnectCause.Unknown, classifier.Classify(null, Default), "无异常无上下文 → Unknown");
        Harness.Equal(DisconnectCause.Unknown,
            classifier.Classify(new InvalidOperationException("weird"), Default), "不可归类 → Unknown（不自动重连）");

        // 7) 平台已离线但 Core 吞掉了异常（ReadAsync 的 catch，SshTransport.cs:338-340）
        Harness.Equal(DisconnectCause.NetworkDrop,
            classifier.Classify(null, new DisconnectContext(false, true, false, true)), "NetworkInterrupted → NetworkDrop");

        // 8) 默认谓词的字符串匹配不会误判普通异常
        Harness.False(DisconnectClassifier.DefaultAuthenticationFailure(new IOException("x")),
            "IOException 不是认证失败");
        Harness.Throws<ArgumentNullException>(
            () => DisconnectClassifier.DefaultAuthenticationFailure(null!), "null 异常拒绝");

        Harness.Pass("Classifier：指纹优先 / 凭据阻断 / 取消 / 正常结束 / 保守 Unknown");
    }
}
