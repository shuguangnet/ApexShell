namespace ApexShell.Mobile.Security;

/// <summary>
/// 当前是否"处在可安全注入命令的提示符上"。
/// <para>
/// 桌面用单个 <c>bool atPrompt</c>（<c>src/App/SessionPane.Tools.cs:19</c>）：
/// 初始 false（第 19 行）、连接时 false（第 114 行）、收到 OSC 7 时 true（第 540 行）、
/// 用户输入时 false（<c>SessionPane.xaml.cs:484</c>）、注入 cd 成功后 false（第 580 行）。
/// 移动端把它变成三态，多出的 <see cref="Unknown"/> 是必要的：
/// 桌面在收到第一条报告前 <c>atPrompt == false</c>，而移动端的连接是异步的，
/// 需要一个"尚未得到任何证据"的独立状态来区分"明确忙碌"与"未知"，
/// 两者的 UI 文案和重试策略不同。
/// </para>
/// </summary>
public enum TerminalPromptState
{
    /// <summary>还没有任何可信证据（未连接 / 刚连接 / 刚重连）。一律拒绝注入。</summary>
    Unknown = 0,

    /// <summary>shell 在提示符上等待输入。唯一允许注入的状态。</summary>
    AtPrompt = 1,

    /// <summary>用户开始输入、已注入、或前台有程序在跑。一律拒绝注入。</summary>
    Busy = 2,
}

/// <summary>
/// <c>atPrompt</c> 的门控状态机。零 MAUI、零 socket，可在 <c>net10.0</c> 单测里精确驱动。
/// <para>
/// **不缓存 alternate screen**：那是渲染层的事实，且会随字节流实时变化。
/// 调用方每次都把 <c>TerminalSessionController.Pump.History.InAlternateScreen</c> 的
/// 当前值传给 <see cref="CanInject"/>，避免"门控以为是 normal screen、实际已经在 vim 里"的陈旧窗口。
/// </para>
/// </summary>
public sealed class TerminalPromptGate
{
    private TerminalPromptState state = TerminalPromptState.Unknown;
    private bool connected;

    public TerminalPromptState State => state;

    public bool Connected => connected;

    /// <summary>状态变化（供状态条显示"终端忙碌"）。在调用线程上触发。</summary>
    public event Action? Changed;

    /// <summary>连接状态变化。断开时清回 <see cref="TerminalPromptState.Unknown"/>。</summary>
    public void SetConnected(bool value)
    {
        if (connected == value) return;
        connected = value;
        state = TerminalPromptState.Unknown;
        Changed?.Invoke();
    }

    /// <summary>
    /// 收到**可信**的目录报告（OSC 7）。这是唯一把状态提升到
    /// <see cref="TerminalPromptState.AtPrompt"/> 的入口。
    /// <para>
    /// 为什么只认 OSC 7：它由 shell 的 <c>PROMPT_COMMAND</c> / <c>precmd</c> 在
    /// 渲染提示符前主动发出（<c>src/App/SessionPane.Tools.cs</c> 的 <c>InstallHook</c>），
    /// 是"shell 正在等输入"的直接证据。而 <c>promptPath</c> 是 <c>terminal.js</c> 用正则
    /// 从屏幕文本**推断**出来的（可能被 <c>cat</c> 打印的类似行误判），所以不提升门控。
    /// </para>
    /// </summary>
    public void MarkTrustedReport()
    {
        if (!connected || state == TerminalPromptState.AtPrompt) return;
        state = TerminalPromptState.AtPrompt;
        Changed?.Invoke();
    }

    /// <summary>用户向 PTY 写了任何输入（xterm、粘贴、工具栏键序）。</summary>
    public void MarkUserInput() => Move(TerminalPromptState.Busy);

    /// <summary>本端刚注入了一条命令（cd 或 hook 安装）。等下一次 OSC 7 才会回到 AtPrompt。</summary>
    public void MarkInjectionSent() => Move(TerminalPromptState.Busy);

    /// <summary>明确知道终端在忙（例如进入 alternate screen、远端进程结束事件）。</summary>
    public void MarkBusy() => Move(TerminalPromptState.Busy);

    /// <summary>会话恢复/重连：回到未知，等新的 OSC 7。</summary>
    public void Reset() => Move(TerminalPromptState.Unknown);

    /// <summary>cd 注入的唯一放行判据。三重门控：连接 + 非 alternate screen + 提示符。</summary>
    public bool CanInject(bool alternateScreenNow) =>
        connected && !alternateScreenNow && state == TerminalPromptState.AtPrompt;

    /// <summary>
    /// hook 安装/刷新的放行判据。**比 <see cref="CanInject"/> 宽松**：允许
    /// <see cref="TerminalPromptState.Unknown"/> —— 否则标准 bash/zsh（必须先装 hook
    /// 才会发第一条 OSC 7）永远无法启用目录同步（鸡生蛋死锁）。
    /// <para>
    /// 仍然拒绝 <see cref="TerminalPromptState.Busy"/>（用户已开始输入 / 前台程序在跑），
    /// 这是与"刚连接"最本质的区别：Unknown 表示"还没有证据"，Busy 表示"有证据表明在忙"。
    /// </para>
    /// </summary>
    public bool CanInstallHook(bool alternateScreenNow) =>
        connected && !alternateScreenNow && state != TerminalPromptState.Busy;

    private void Move(TerminalPromptState next)
    {
        if (state == next) return;
        state = next;
        Changed?.Invoke();
    }
}
