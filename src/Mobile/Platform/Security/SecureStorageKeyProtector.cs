// src/Mobile/Platform/Security/SecureStorageKeyProtector.cs（新增）
using Microsoft.Maui.Storage;

namespace ApexShell.Mobile.Platform.Security;

/// <summary>
/// 设备密钥的移动端实现：
/// <list type="bullet">
/// <item>iOS → Keychain（MAUI Essentials 的 SecureStorage 后端）。</item>
/// <item>Android → Keystore 支持的加密存储（MAUI Essentials 的 SecureStorage 后端）。</item>
/// </list>
/// 只做平台适配；载荷校验、缺失/损坏区分、失败不重建都在 <see cref="KeyProtectorBase"/> 里。
/// </summary>
internal sealed class SecureStorageKeyProtector : KeyProtectorBase
{
    public SecureStorageKeyProtector(IBiometricGate? biometrics = null)
        : base(new MauiSecretStore(SecureStorage.Default), biometrics)
    {
    }
}
