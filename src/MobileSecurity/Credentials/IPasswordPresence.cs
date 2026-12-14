// src/MobileSecurity/Credentials/IPasswordPresence.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 「这个连接是否已保存密码」的能力。仓库里 <c>PortableCredentials.HasPassword</c> 是 public，
/// 但它是**具体类**上的成员（`PortableCredentials` 是 sealed，`ISshCredentials` 没有这个方法）。
/// 移动 UI 通过本接口判断，避免 `credentials is PortableCredentials` 这种脆弱的类型判断
/// （桌面 MainWindow.xaml.cs:482 就是这种写法，移动端不复制它）。
/// </summary>
public interface IPasswordPresence
{
    bool HasPassword(ServerProfile server);
}
