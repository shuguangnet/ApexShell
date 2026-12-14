// src/MobileSecurity/Interaction/ITerminalCommandLibrary.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 命令补全的数据源：**只有**历史、快捷命令与静态命令表。
/// <para>
/// **明确不做 SFTP 目录补全**：桌面把 <c>DirectoryRows</c>（SFTP 目录项）合并进补全
/// （`SessionPane.Tools.cs:432-440`），移动端由 T7（目录联动）与 T8（文件浏览器）提供数据后
/// 再扩展本接口，T6 不引入任何 SFTP 类型。
/// </para>
/// </summary>
public interface ITerminalCommandLibrary
{
    IReadOnlyList<string> History { get; }
    IReadOnlyList<string> Snippets { get; }

    /// <summary>记录一条执行过的命令（与桌面 <c>LocalTools.Remember</c> 同口径：去重、上限 500、忽略前导空白）。</summary>
    void Remember(string command);
}
