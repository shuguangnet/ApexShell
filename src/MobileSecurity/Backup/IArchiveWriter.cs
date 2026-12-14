// src/MobileSecurity/Backup/IArchiveWriter.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// <see cref="WorkspaceBackup.Export"/> 的注入点。存在的唯一理由是故障注入测试：
/// 要验证「导出失败后 header 一定回到设备密钥」，必须在 Export 抛异常时观察状态。
/// 生产实现只有 <see cref="CoreArchiveWriter"/>（一行委托，不改 Core）。
/// </summary>
public interface IArchiveWriter
{
    void Export(string directory, string target, string password, BackupSummary counts);
}

public sealed class CoreArchiveWriter : IArchiveWriter
{
    public void Export(string directory, string target, string password, BackupSummary counts) =>
        WorkspaceBackup.Export(directory, target, password, counts);
}
