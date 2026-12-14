// src/Mobile/Platforms/iOS/IosBackupExclusion.cs（新增）
using Foundation;

namespace ApexShell.Mobile.Platform.Storage;

internal static class IosBackupExclusion
{
    /// <summary>
    /// 给目录打上 <c>NSURLIsExcludedFromBackupKey</c>，避免加密工作区随 iCloud 备份漂移。
    /// <para>
    /// 幂等：重复调用只是覆盖同一属性；失败只记录，不阻断启动（备份策略是纵深防御，不是功能前置）。
    /// </para>
    /// <para>
    /// **待实测 M5**：<c>NSUrl.SetResource</c> 的绑定签名在不同 .NET for iOS 版本上有差异
    /// （参数顺序 / 是 <c>SetResource</c> 还是 <c>SetResourceValue</c>）。若签名不符，按编译器提示调整，
    /// 逻辑不变：key = <c>NSUrl.IsExcludedFromBackupKey</c>，value = <c>NSNumber.FromBoolean(true)</c>。
    /// </para>
    /// </summary>
    internal static void Exclude(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
        using var url = NSUrl.FromFilename(directory);
        using var flag = NSNumber.FromBoolean(true);
        if (!url.SetResource(flag, NSUrl.IsExcludedFromBackupKey, out var error) && error is not null)
            Console.Error.WriteLine($"backup-exclusion failed: {error.LocalizedDescription}");
    }
}
