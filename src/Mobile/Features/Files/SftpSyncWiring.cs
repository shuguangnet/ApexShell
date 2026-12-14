using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Files;

/// <summary>
/// 把 <see cref="SftpDirectoryNavigator"/> 的导航结果回报给 T7 的
/// <c>SftpTerminalSyncCoordinator</c>。**这是全项目唯一一处把"文件面板"和"终端联动"接起来的地方**。
/// <para>
/// 逐行对照 T7 §3.2 的调用约定：
/// <list type="bullet">
/// <item>用户导航成功后 → <c>OnUserDirectoryAsync(tabId, path, token)</c>（协同器内部做 atPrompt /
///       alternate screen / 开关 / 单引号转义门控，成功才发 <c>" cd -- '…'\r"</c>）；</item>
/// <item>终端驱动的导航成功后 → <c>OnTerminalDirectory(tabId, path)</c>（**只同步基准目录，绝不注入**）。</item>
/// </list>
/// 两类回报都不吞异常以外的副作用：注入被拒只是"终端没跟过去"，目录本身已经切好了。
/// </para>
/// </summary>
internal sealed class CoordinatorNavigationReporter(SftpTerminalSyncCoordinator coordinator)
    : ISftpNavigationReporter
{
    public async Task OnNavigatedByUserAsync(string tabId, string path, CancellationToken cancellationToken)
    {
        CdInjection injection = await coordinator
            .OnUserDirectoryAsync(tabId, path, cancellationToken)
            .ConfigureAwait(false);
        // 不抛出：导航已经成功，注入结果只影响状态条（T7 的 StatusChanged 也会回报同一原因）。
        _ = injection.Reason;
    }

    public void OnNavigatedByTerminal(string tabId, string? path) =>
        coordinator.OnTerminalDirectory(tabId, path);
}
