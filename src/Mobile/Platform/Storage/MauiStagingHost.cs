// src/Mobile/Platform/Storage/MauiStagingHost.cs（新增）
namespace ApexShell.Mobile.Platform.Storage;

/// <summary>
/// 暂存的 MAUI 装配与冷启动清扫。
/// <para>
/// 「冷启动」定义：进程启动 + 工作区解锁成功后**一次**。不在每次页面切换时调用，
/// 因为一次传输可能正在使用 staging 文件（`RemoteFiles.UploadAsync` 会持有 FileStream）。
/// </para>
/// <para>
/// 清扫范围刻意只有「自身命名模式」的文件（<see cref="PrivateDirectoryStaging"/> 的
/// <c>OwnedName</c> 正则），因此不会误删系统/其他组件写入 Cache 的内容（§5.5 有断言）。
/// </para>
/// </summary>
internal static class MauiStagingHost
{
    private static PrivateDirectoryStaging? staging;

    internal static PrivateDirectoryStaging Current => staging ??= new PrivateDirectoryStaging(
        ApexShell.Mobile.Platform.Security.MauiKeyPaths.StagingDirectory,
        new MauiFreeSpaceProbe());

    /// <summary>App 启动、工作区解锁后调用一次。返回清理结果用于诊断（不弹 UI）。</summary>
    internal static StagingPurgeResult PurgeOnColdStart() => Current.Purge(olderThan: null);
}
