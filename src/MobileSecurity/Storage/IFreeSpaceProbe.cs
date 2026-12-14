// src/MobileSecurity/Storage/IFreeSpaceProbe.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 可用空间探测。返回 null = 平台不支持/无法判断（此时只做上限检查，放行）。
/// 移动端实现见 <c>MauiFreeSpaceProbe</c>（<c>DriveInfo.AvailableFreeSpace</c> 在沙盒内的
/// 行为需实测 M8；失败时返回 null 是安全的降级）。
/// </summary>
public interface IFreeSpaceProbe
{
    long? AvailableBytes(string directory);
}

public sealed class DriveFreeSpaceProbe : IFreeSpaceProbe
{
    public long? AvailableBytes(string directory)
    {
        try
        {
            string full = Path.GetFullPath(directory);
            string root = Path.GetPathRoot(full) ?? "/";
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception error) when (error is IOException or ArgumentException
            or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            return null;
        }
    }
}
