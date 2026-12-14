// src/Mobile/Platform/Security/MauiKeyPaths.cs（新增）
namespace ApexShell.Mobile.Platform.Security;

internal static class MauiKeyPaths
{
    // MAUI: ApplicationDataDirectory（iOS = Library，Android = filesDir 的父级 app data）
    // 与桌面同构：{root}/Data 作为 WorkspaceStore 目录，PortableRoot = {root}
    internal static string WorkspaceRoot => Path.Combine(FileSystem.AppDataDirectory, "ApexShell");
    internal static string WorkspaceDataDirectory => Path.Combine(WorkspaceRoot, "Data");

    // 暂存一律在 Cache：iOS 的 Library/Caches 不参与 iCloud 备份，Android cacheDir 不参与 auto backup。
    internal static string StagingDirectory => Path.Combine(FileSystem.CacheDirectory, "apexshell-staging");

    // 切换中标记：与工作区同根，但不进 Data（不进备份、不进 Slots）
    internal static string PendingKeySwitchPath => Path.Combine(WorkspaceRoot, "pending-key-switch.txt");
}
