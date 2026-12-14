// src/MobileSecurity/Storage/ILocalPathPolicy.cs（新增）
namespace ApexShell.Mobile.Security;

public interface ILocalPathPolicy
{
    /// <summary>
    /// 文件系统是否区分大小写。iOS（APFS 默认不区分）与 Android（ext4/f2fs 区分）不同，
    /// 影响「同名冲突」判定：保守做法是**始终按不区分**比较，宁可多提示一次冲突。
    /// </summary>
    bool IsCaseSensitive { get; }

    /// <summary>把远端文件名变成可安全落盘的建议名（可能改变内容，绝不抛异常）。</summary>
    string SanitizeFileName(string remoteName);

    /// <summary>在目录下拼接子项，并断言结果仍在目录内（防 <c>../</c>、绝对路径）。</summary>
    string CombineInside(string directory, string childName);

    bool IsInside(string directory, string candidate);

    /// <summary>断言一个暂存路径符合策略（供 <see cref="IFileStaging"/> 实现复用）。</summary>
    void ValidateStagingPath(string path, string stagingRoot);
}
