namespace ApexShell.Mobile.Security;

/// <summary>SFTP 面板导航的发起方。<b>回环抑制的第一道闸</b>：只有 <see cref="User"/> 才允许反向注入 cd。</summary>
public enum SftpNavigationOrigin
{
    /// <summary>用户在文件面板里点目录 / 输入路径 / 点上级。</summary>
    User = 0,

    /// <summary>终端目录变化驱动（<c>cd</c>/<c>pushd</c>/<c>z</c>…）。</summary>
    Terminal = 1,
}

/// <summary>联动状态回报（供状态条显示原因；**不代表**命令一定成功，见 <c>TerminalDirectoryTracker.ConfirmInjection</c>）。</summary>
public enum SftpCdStatus
{
    /// <summary>终端目录变化，文件面板已跟随 / 已注入 cd。</summary>
    FollowingTerminal = 0,

    /// <summary>终端忙碌（未在提示符 / 前台有程序 / alternate screen），文件面板独立切换了目录。</summary>
    TerminalBusy = 1,

    /// <summary>连接已断开（或发送通道抛 IO 异常）。</summary>
    NotConnected = 2,

    /// <summary>联动开关关闭，或该标签不是当前激活标签。</summary>
    Disabled = 3,

    /// <summary>路径不合法（超长 / 控制字符 / 非绝对 / 家目录未知）。</summary>
    InvalidPath = 4,

    /// <summary>SFTP 导航被拒（目录不存在 / 无权限）。</summary>
    NavigationRejected = 5,

    /// <summary>SFTP 导航抛异常（IO / 连接）。</summary>
    NavigationFailed = 6,
}

/// <summary>
/// 终端侧"目录报告"的来源抽象。<see cref="TerminalSessionSyncAdapter"/> 把
/// T6 的 <c>TerminalUiCommandRouter.WorkingDirectoryChanged</c> / <c>PromptPathChanged</c>
/// （<c>T6-touch-tabs-plan.md</c> §2.6，public 事件）转发到这里。
/// <para>回调可能来自 WebView 桥线程（T5 §1.3），实现方不得直接触碰 UI。</para>
/// </summary>
public interface ITerminalDirectorySource
{
    /// <summary><c>{type:"cwd"}</c>（OSC 7），对应 <c>router.UpdateWorkingDirectory</c>。</summary>
    event Action<string>? WorkingDirectoryChanged;

    /// <summary><c>{type:"promptPath"}</c>，对应 <c>router.UpdatePromptPath</c>。</summary>
    event Action<string, string>? PromptPathChanged;
}

/// <summary>
/// 用户输入的观察点。T5 的 <c>TerminalSessionController</c> 目前**没有**任何输入事件
/// （<c>T5-terminal-engine-plan.md</c> §1.12 的 <c>OnInput</c> 直接 <c>TrySend</c>），
/// 而 <c>atPrompt</c> 必须知道"用户是否已经开始输入"——否则用户在提示符后敲
/// <c>vim</c> 回车、SFTP 随即切目录时，<c>cd</c> 会打进 vim。
/// 因此 T7 请求 T5 增加一个事件（§5 的逐行 diff），本接口是它的适配。
/// </summary>
public interface ITerminalInputSignal
{
    /// <summary>用户向 PTY 写了输入（xterm 的 <c>input</c>、粘贴、工具栏键序）。</summary>
    event Action? UserInputSent;
}

/// <summary>
/// 终端写入通道（<c>cd</c> 与 hook 安装脚本的唯一出口）。
/// <see cref="TerminalSessionSyncAdapter"/> 把 T5 的
/// <c>TerminalSessionController.SendTextAsync(string, CancellationToken)</c>
/// 与 <c>Pump.History.InAlternateScreen</c>（均已在 T5 public）转发到这里。
/// </summary>
public interface ITerminalCdSink
{
    /// <summary>会话是否处于 <c>TerminalSessionState.Connected</c>。</summary>
    bool Connected { get; }

    /// <summary>
    /// 实时读取：前台是否处于 alternate screen。
    /// <c>true</c> 表示 vim / top / less 正在占用屏幕，<b>任何</b>注入都必须拒绝。
    /// </summary>
    bool InAlternateScreen { get; }

    /// <summary>写入一段文本（内部走 <c>TerminalSession.TrySend</c>，共享 1M 字符 / 4096 消息队列上限）。</summary>
    Task SendTextAsync(string text, CancellationToken token);
}

/// <summary>
/// OSC 7 上报脚本，逐字符复刻桌面 <c>src/App/SessionPane.Tools.cs:500-503</c>。
/// <para>
/// 两个常量的前导空格都是**故意**的：<see cref="InstallCommand"/> 的首行保留 1 个空格
/// （raw string 缩进规则），<see cref="RefreshCommand"/> 同样以空格开头，
/// 让 <c>HISTCONTROL=ignorespace</c> 的 shell 不把联动脚本记进历史。
/// </para>
/// </summary>
public static class TerminalDirectoryHook
{
    /// <summary>
    /// 已装过 hook 时的刷新命令。桌面：<c>(hookInstalled ? " _sw_report_dir" : InstallHook)</c>
    /// ——第二次启用只重新声明函数，**不**重装（重复 <c>add-zsh-hook</c> 会让 zsh 每次
    /// 提示符都执行两遍脚本）。
    /// </summary>
    public const string RefreshCommand = " _sw_report_dir";

    /// <summary>
    /// 首次安装：bash 写 <c>PROMPT_COMMAND</c>（带幂等判断），zsh 用 <c>add-zsh-hook precmd</c>，
    /// 其它 shell 打印一句提示（不报错、不阻塞）。
    /// </summary>
    public const string InstallCommand = """
         _sw_report_dir() { printf '\033]7;file://ssh-workbench.local%s\007' "$PWD"; }; if [ -n "$BASH_VERSION" ]; then case "$PROMPT_COMMAND" in *_sw_report_dir*) ;; *) PROMPT_COMMAND="_sw_report_dir; $PROMPT_COMMAND" ;; esac; elif [ -n "$ZSH_VERSION" ]; then autoload -Uz add-zsh-hook && add-zsh-hook precmd _sw_report_dir; else echo 'Path sync requires bash or zsh'; fi
        """;

    /// <summary>完整命令行（含 <c>\r</c>）。</summary>
    public static string Command(bool hookInstalled) =>
        (hookInstalled ? RefreshCommand : InstallCommand) + "\r";
}

/// <summary>
/// SFTP 浏览面板的导航契约。<b>由 T8 的 SFTP 浏览器实现</b>；T7 只依赖这三个成员。
/// <para>
/// 为什么要 navigator 而不是直接调 <c>RemoteFiles</c>：<c>src/Core/RemoteFiles.cs</c> 的
/// <c>ListAsync</c> 是"读目录"，而联动需要的是"面板导航"（清理筛选、更新位置栏、
/// 同步目录树、串行化 40s 超时、取消上一个动作），这些在桌面是
/// <c>SessionPane.Files.cs</c> 的 <c>NavigateAsync</c>，移动端属于 T8。
/// </para>
/// <para>
/// 为什么每个标签一个 navigator（<see cref="TerminalSyncBinding"/> 里持有）：
/// 桌面的 <c>SessionPane</c> 每标签持有自己的 <c>RemoteFiles</c>（<c>SessionPane.Files.cs</c>），
/// 每个 SFTP 会话有自己的 <c>Home</c>（<c>RemoteFiles.cs:20</c> <c>Home = client.WorkingDirectory</c>）。
/// 共享一个 navigator 会让两个标签的 <c>~</c> 展开与相对路径解析互相污染。
/// </para>
/// </summary>
public interface ISftpDirectoryNavigator
{
    /// <summary>当前浏览目录（绝对、已折叠）。<c>null</c> = SFTP 尚未就绪。</summary>
    string? CurrentDirectory { get; }

    /// <summary>家目录（<c>RemoteFiles.Home</c>）。用于展开 <c>~</c>；未知时返回 <c>null</c>。</summary>
    string? HomeDirectory { get; }

    /// <summary>
    /// 切换目录。实现方负责串行化（桌面用 <c>RemoteFiles</c> 内部的 <c>SemaphoreSlim</c>）
    /// 与超时（桌面 40s）。返回 <c>false</c> 表示目录不可达（不存在/无权限），
    /// 由 T7 把状态回报给 UI 并等待终端下一次报告纠正。
    /// </summary>
    Task<bool> NavigateAsync(string absolutePath, SftpNavigationOrigin origin, CancellationToken token);
}
