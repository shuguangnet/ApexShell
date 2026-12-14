using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>一次目录报告的来源。优先级：<see cref="WorkingDirectory"/>（OSC 7）高于 <see cref="PromptPath"/>（推断）。</summary>
public enum DirectoryReportKind
{
    /// <summary>OSC 7 <c>cwd</c>，来自 <c>terminal.js</c> 的 <c>registerOscHandler(7)</c>。</summary>
    WorkingDirectory = 0,

    /// <summary><c>promptPath</c>，来自 <c>terminal.js</c> 的 <c>schedulePromptCheck()</c> 正则推断。</summary>
    PromptPath = 1,
}

/// <summary>追踪器对一次报告的处置结论。</summary>
public enum DirectoryReportDecision
{
    /// <summary>校验失败 / 去重 / 联动关闭 / 与当前 SFTP 目录相同。</summary>
    Ignored = 0,

    /// <summary>需要让 SFTP 浏览面板跟到 <see cref="DirectoryReport.AbsolutePath"/>。</summary>
    FollowFiles = 1,

    /// <summary>这是本端注入 <c>cd</c> 的回显，只更新追踪器状态，**不得**再驱动 SFTP（防回环）。</summary>
    EchoSuppressed = 2,
}

/// <summary>一次目录报告的完整结论（原始文本、归一化绝对路径、处置）。</summary>
public readonly record struct DirectoryReport(
    DirectoryReportKind Kind,
    string RawPath,
    string? AbsolutePath,
    DirectoryReportDecision Decision)
{
    public bool ShouldNavigate => Decision == DirectoryReportDecision.FollowFiles && AbsolutePath is not null;
}

/// <summary>拒绝注入 <c>cd</c> 的原因。每一项都对应一条明确的 UI 文案（见 <c>SftpCdStatus</c>）。</summary>
public enum CdInjectionReason
{
    Sent = 0,
    NotConnected,
    FollowDisabled,
    NotAtPrompt,
    AlternateScreen,
    InvalidPath,
    Unquotable,

    /// <summary>该标签不是当前激活标签：绝不跨标签注入（防串台）。</summary>
    InactiveTab,
}

/// <summary>
/// 一条待发送的 cd 命令（或拒绝原因）。<see cref="Target"/> 是**归一化后的绝对路径**，
/// 用于识别"这条命令的回显"，是防回环的关键。
/// </summary>
public readonly record struct CdInjection(CdInjectionReason Reason, string Command, string Target)
{
    public bool Sent => Reason == CdInjectionReason.Sent;
}

/// <summary>
/// 单标签的终端目录追踪器：把 <c>cwd</c> / <c>promptPath</c> 的原始文本变成一个
/// "要不要让 SFTP 跟过来"的结论，并把 SFTP 的目录变成"能不能安全发一条 cd"。
/// <para>
/// **逐行对齐桌面** <c>src/App/SessionPane.Tools.cs:535-580</c> 与
/// <c>src/App/MainWindow.Restore.cs:305-312</c>：
/// 校验（长度/控制字符/前缀）、身份校正、<c>SkipRestoredLoginDirectory</c>、
/// <c>lastTerminalDirectory</c> 去重、<c>ResolveDirectory</c> 的 <c>~</c>/相对/折叠、
/// <c>atPrompt</c> 提升条件。唯一的**有意差异**是新增
/// <see cref="DirectoryReportDecision.EchoSuppressed"/>（桌面靠 <c>pendingFromUser=false</c>
/// 让 NavigateAsync 不回调 <c>SyncTerminalDirectory</c> 来防回环；移动端的 SFTP 导航是异步的，
/// 需要一个显式的"这是我自己刚发的 cd 的回显"标记）。
/// </para>
/// <para>线程：所有方法都在注入的锁外被单线程调用（协同器串行化）；本类不做线程同步。</para>
/// </summary>
public sealed class TerminalDirectoryTracker
{
    private readonly TerminalPromptGate gate = new();
    private string? loginUser;
    private string? home;
    private string? currentDirectory;
    private string? lastRawDirectory;
    private string? lastAbsoluteDirectory;
    private string? pendingInjectionTarget;
    private string? restoredDirectory;
    private bool awaitingLoginDirectory;
    private bool hookInstalled;

    public TerminalDirectoryTracker(string tabId)
    {
        if (string.IsNullOrEmpty(tabId)) throw new ArgumentException("标签 id 不能为空。", nameof(tabId));
        TabId = tabId;
    }

    public string TabId { get; }

    public TerminalPromptGate Gate => gate;

    /// <summary>终端 → SFTP：终端目录变化后让文件面板跟过来（桌面 <c>FollowPath</c>）。</summary>
    public bool FollowTerminal { get; set; }

    /// <summary>SFTP → 终端：用户在文件面板换目录后让终端 <c>cd</c> 过去（桌面 <c>AutoPath</c> + <c>SyncTerminalDirectory</c>）。</summary>
    public bool FollowFiles { get; set; }

    /// <summary>OSC 7 上报 hook 是否已安装（对应桌面 <c>hookInstalled</c>）。</summary>
    public bool HookInstalled
    {
        get => hookInstalled;
        set => hookInstalled = value;
    }

    public string? LoginUser => loginUser;

    public string? HomeDirectory => home;

    /// <summary>SFTP 浏览面板当前目录（绝对、已折叠）。<c>null</c> = SFTP 未就绪。</summary>
    public string? CurrentDirectory => currentDirectory;

    /// <summary>最近一次被接受的原始报告（可能含 <c>~</c> 或相对形式）。</summary>
    public string? LastRawDirectory => lastRawDirectory;

    /// <summary>最近一次被接受的归一化绝对路径。</summary>
    public string? LastAbsoluteDirectory => lastAbsoluteDirectory;

    /// <summary>已注入但还没看到回显的目标路径；非空时下一次同路径报告按回显处理。</summary>
    public string? PendingInjectionTarget => pendingInjectionTarget;

    /// <summary>是否还在等"恢复现场后的第一条登录目录"（对应桌面 <c>awaitingLoginDirectory</c>）。</summary>
    public bool AwaitingLoginDirectory => awaitingLoginDirectory;

    public void SetLoginUser(string? user) => loginUser = string.IsNullOrEmpty(user) ? null : user;

    public void SetHomeDirectory(string? directory) => home = NormalizeKnown(directory);

    /// <summary>SFTP 侧导航完成后同步基准目录（用于把相对路径解析成绝对路径）。</summary>
    public void SetCurrentDirectory(string? directory) => currentDirectory = NormalizeKnown(directory);

    public void SetConnected(bool value)
    {
        gate.SetConnected(value);
        if (!value) pendingInjectionTarget = null;
    }

    /// <summary>
    /// 恢复现场：保存的浏览目录应当"赢一次"，不让新 shell 的首条登录目录把面板拽走。
    /// 对应桌面 <c>MainWindow.Restore.cs</c> 的 <c>restoredDirectory</c> / <c>awaitingLoginDirectory</c>。
    /// </summary>
    public void MarkRestoredDirectory(string? directory)
    {
        restoredDirectory = NormalizeKnown(directory);
        awaitingLoginDirectory = restoredDirectory is not null;
    }

    /// <summary>恢复现场保存的浏览目录（消费一次）。协同器在首次导航时用它。</summary>
    public string? TakeRestoredDirectory()
    {
        string? value = restoredDirectory;
        restoredDirectory = null;
        return value;
    }

    /// <summary>用户向 PTY 写了输入：门控转忙，并清掉"等回显"的标记（用户已经离开那条命令）。</summary>
    public void OnUserInput()
    {
        pendingInjectionTarget = null;
        gate.MarkUserInput();
    }

    /// <summary>显式告知前端进入了 alternate screen（可选；门控本身不缓存该状态）。</summary>
    public void OnAlternateScreen(bool value)
    {
        if (value) gate.MarkBusy();
    }

    /// <summary><c>{type:"cwd", data}</c>（OSC 7）。<c>inferred = false</c>。</summary>
    public DirectoryReport ReportWorkingDirectory(string? path) =>
        Report(DirectoryReportKind.WorkingDirectory, path, user: null);

    /// <summary><c>{type:"promptPath", user, path}</c>（提示符推断）。<c>inferred = true</c>。</summary>
    public DirectoryReport ReportPromptPath(string? user, string? path) =>
        Report(DirectoryReportKind.PromptPath, path, user);

    /// <summary>
    /// 把 SFTP 的目录变成一条可发送的 cd。<paramref name="alternateScreenNow"/> 由调用方
    /// 实时读取（<c>controller.Pump.History.InAlternateScreen</c>），不在此缓存。
    /// </summary>
    public CdInjection TryBuildCd(string? absolutePath, bool alternateScreenNow)
    {
        if (!gate.Connected) return Reject(CdInjectionReason.NotConnected, absolutePath);
        if (!FollowFiles) return Reject(CdInjectionReason.FollowDisabled, absolutePath);
        if (alternateScreenNow) return Reject(CdInjectionReason.AlternateScreen, absolutePath);
        if (!gate.CanInject(alternateScreenNow)) return Reject(CdInjectionReason.NotAtPrompt, absolutePath);
        if (!TerminalPathPolicy.IsValid(absolutePath) || !absolutePath!.StartsWith('/'))
            return Reject(CdInjectionReason.InvalidPath, absolutePath);
        if (!PosixShellQuote.TryQuote(absolutePath, out string quoted))
            return Reject(CdInjectionReason.Unquotable, absolutePath);
        string target = Fold(absolutePath);
        return new CdInjection(CdInjectionReason.Sent, PosixShellQuote.CdPrefix + quoted + PosixShellQuote.CdTerminator, target);
    }

    /// <summary>
    /// 生成 hook 安装/刷新命令。门控比 <see cref="TryBuildCd"/> **宽松**：允许在
    /// <see cref="TerminalPromptState.Unknown"/> 下安装（桌面同样不要求 atPrompt：
    /// <c>SessionPane.Tools.cs:505-517</c> 只校验 shell 可用），否则标准 bash/zsh
    /// 永远发不出第一条 OSC 7 —— 初始 Unknown 会永久拒绝安装（鸡生蛋死锁）。
    /// 仍然拦截：未连接、alternate screen、以及**明确忙碌**（用户已在敲命令）。
    /// </summary>
    public CdInjection TryBuildHook(bool alternateScreenNow)
    {
        if (!gate.Connected) return Reject(CdInjectionReason.NotConnected, null);
        if (alternateScreenNow) return Reject(CdInjectionReason.AlternateScreen, null);
        if (!gate.CanInstallHook(alternateScreenNow)) return Reject(CdInjectionReason.NotAtPrompt, null);
        return new CdInjection(CdInjectionReason.Sent, TerminalDirectoryHook.Command(hookInstalled), string.Empty);
    }

    /// <summary>
    /// 命令已交给发送通道：记录目标路径并关门控。
    /// <para>
    /// **乐观确认**（与桌面 <c>if (shell.TrySend(...)) atPrompt = false;</c> 同构）：
    /// T5 的 <c>SendTextAsync</c> 失败时只调用 <c>ui.ShowInputRejected()</c>，不向调用方返回 bool，
    /// 所以协同器无法区分成功与失败。失败的真实后果是"门控停在 Busy、下一次 OSC 7 才恢复"，
    /// 属于**安全侧失败**（不注入 &gt; 误注入），不需要额外补偿。
    /// </para>
    /// </summary>
    public void ConfirmInjection(CdInjection injection)
    {
        if (!injection.Sent) return;
        pendingInjectionTarget = injection.Target;
        gate.MarkInjectionSent();
    }

    /// <summary>清掉"等回显"标记（协同器在标签切走或用户输入时调用）。</summary>
    public void ClearPendingInjection() => pendingInjectionTarget = null;

    /// <summary>
    /// 折叠 <c>.</c> 与 <c>..</c>，返回以 <c>/</c> 开头的绝对路径。
    /// 与桌面 <c>ResolveDirectory</c> 的折叠段逐行等价（含"<c>..</c> 到根就不再退"）。
    /// </summary>
    public static string Fold(string path)
    {
        var parts = new List<string>();
        foreach (string item in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (item == ".") continue;
            if (item == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(item);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>
    /// <c>~</c> / <c>~/</c> / 相对路径 → 绝对路径，再折叠。
    /// 家目录未知时返回 <c>null</c>（**拒绝猜测**）：桌面此时会抛 NRE，移动端选择安全降级。
    /// </summary>
    public string? Resolve(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string combined;
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
        {
            string? root = home;
            if (string.IsNullOrEmpty(root)) return null;
            combined = path == "~" ? root : RemoteFiles.Combine(root, path[2..]);
        }
        else if (path.StartsWith('/'))
        {
            combined = path;
        }
        else
        {
            string? baseDirectory = currentDirectory;
            if (string.IsNullOrEmpty(baseDirectory)) return null;
            combined = RemoteFiles.Combine(baseDirectory, path);
        }
        return Fold(combined);
    }

    private DirectoryReport Report(DirectoryReportKind kind, string? path, string? user)
    {
        if (!gate.Connected || !TerminalPathPolicy.IsValid(path))
            return new DirectoryReport(kind, path ?? string.Empty, null, DirectoryReportDecision.Ignored);

        bool inferred = kind == DirectoryReportKind.PromptPath;
        string corrected;
        if (inferred)
        {
            // 桌面 SessionPane.xaml.cs:468-476 的三分支，一分不差。
            string? login = loginUser;
            if (login is { Length: > 0 } && string.Equals(user, login, StringComparison.Ordinal))
            {
                corrected = path!;
            }
            else if (string.Equals(user, "root", StringComparison.Ordinal) && path!.StartsWith("~", StringComparison.Ordinal))
            {
                corrected = "/root" + path![1..];
            }
            else if (path!.StartsWith('/'))
            {
                corrected = path!;
            }
            else
            {
                return new DirectoryReport(kind, path!, null, DirectoryReportDecision.Ignored);
            }
        }
        else
        {
            corrected = path!;
        }

        if (SkipRestoredLoginDirectory(corrected))
            return new DirectoryReport(kind, corrected, null, DirectoryReportDecision.Ignored);

        // 桌面：if (!inferred && FollowPath) atPrompt = true;
        if (!inferred && FollowTerminal) gate.MarkTrustedReport();

        // 桌面：if (inferred && (hookInstalled && FollowPath || lastTerminalDirectory == path)) return;
        if (inferred && ((hookInstalled && FollowTerminal) || string.Equals(lastRawDirectory, corrected, StringComparison.Ordinal)))
            return new DirectoryReport(kind, corrected, null, DirectoryReportDecision.Ignored);

        lastRawDirectory = corrected;
        string? absolute = Resolve(corrected);
        if (absolute is null)
            return new DirectoryReport(kind, corrected, null, DirectoryReportDecision.Ignored);

        // 防回环：这是本端刚注入的 cd 的回显。
        if (pendingInjectionTarget != null && string.Equals(absolute, pendingInjectionTarget, StringComparison.Ordinal))
        {
            pendingInjectionTarget = null;
            lastAbsoluteDirectory = absolute;
            return new DirectoryReport(kind, corrected, absolute, DirectoryReportDecision.EchoSuppressed);
        }

        lastAbsoluteDirectory = absolute;

        // 桌面：if (AutoPath.IsChecked != true && FollowPath.IsChecked != true) return;
        if (!FollowTerminal && !FollowFiles)
            return new DirectoryReport(kind, corrected, absolute, DirectoryReportDecision.Ignored);

        // 桌面 ApplyPendingDirectory：if (path != currentPath) NavigateAsync(...)
        if (string.Equals(absolute, currentDirectory, StringComparison.Ordinal))
            return new DirectoryReport(kind, corrected, absolute, DirectoryReportDecision.Ignored);

        return new DirectoryReport(kind, corrected, absolute, DirectoryReportDecision.FollowFiles);
    }

    /// <summary>
    /// 桌面 <c>MainWindow.Restore.cs:305-312</c>：新 shell 的登录目录让位给保存的浏览路径一次；
    /// 若用户显式开了"跟随终端"，则**不**跳过（用户意图优先）。
    /// </summary>
    private bool SkipRestoredLoginDirectory(string path)
    {
        if (!awaitingLoginDirectory) return false;
        awaitingLoginDirectory = false;
        if (FollowTerminal) return false;
        lastRawDirectory = path;
        return true;
    }

    private static string? NormalizeKnown(string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return null;
        if (!directory.StartsWith('/')) return null;
        return Fold(directory);
    }

    private static CdInjection Reject(CdInjectionReason reason, string? path) =>
        new(reason, string.Empty, path is null ? string.Empty : path);
}
