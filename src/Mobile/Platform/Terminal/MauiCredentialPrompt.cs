// src/Mobile/Platform/Terminal/MauiCredentialPrompt.cs（新增）
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// 登录口令输入（<c>TerminalConnectionRequest.Secret</c> 的来源）。
/// 与桌面 <c>ServerEditor</c> 的口令字段同义；T6 只负责"取一次口令"，
/// 保存与否由 T3 的 <c>MobileCredentials</c> 决定（`TerminalConnectionRequest.RememberSecret`）。
/// </summary>
internal static class MauiCredentialPrompt
{
    internal static async Task<string?> AskAsync(Page page, ServerProfile server, bool managedKey, CancellationToken token)
    {
        if (managedKey) return "";   // 密钥库私钥：Core 用 SshKeyLibrary.Open，Secret 传空串（T5 §1.11）
        string label = $"{server.Username}@{server.Endpoint} 的登录密码";
        string? value = await page.DisplayPromptAsync(
            "登录认证", label, "连接", "取消", "密码", 1024, Keyboard.Password, string.Empty)
            .ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
