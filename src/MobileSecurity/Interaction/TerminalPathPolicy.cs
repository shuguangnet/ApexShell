// src/MobileSecurity/Interaction/TerminalPathPolicy.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 路径上报的校验。逐条对齐桌面 <c>SessionPane.Tools.cs:512-514</c> 的
/// <c>path.Length &gt;= 8192 || path.Any(char.IsControl) || !(path.StartsWith('/') || path == "~" || path.StartsWith("~/"))</c>。
/// </summary>
public static class TerminalPathPolicy
{
    public const int MaxPathLength = 8192;

    public static bool IsValid(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length >= MaxPathLength) return false;
        foreach (char character in path)
            if (char.IsControl(character)) return false;
        return path.StartsWith('/') || path == "~" || path.StartsWith("~/", StringComparison.Ordinal);
    }
}
