// src/MobileSecurity/Terminal/ITerminalView.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 视图 → 引擎的上行桥。15 个方法逐一对应 <c>src/App/Terminal/terminal.js</c> 的 15 类上行消息
/// （17 个 <c>postMessage</c> 调用点去重后的结果，见 §2.2）。实现方是
/// <c>src/Mobile/Platform/Terminal/HybridWebViewTerminalView.cs</c>（§2.9）。
/// <para>
/// 硬约束：所有回调都可能来自 WebView 的桥线程（Android 的 JS 桥不保证主线程），
/// 实现不得在回调里直接触碰 UI 控件；<see cref="TerminalSessionController"/> 只做纯内存/队列操作。
/// </para>
/// </summary>
public interface ITerminalBridge
{
    /// <summary><c>{type:"ready"}</c>（terminal.js:485，字体度量完成后的唯一就绪信号）。</summary>
    void OnReady(ITerminalView view);

    /// <summary><c>{type:"resize", cols, rows, width, height}</c>（terminal.js:237）。</summary>
    void OnResize(ITerminalView view, TerminalSize size);

    /// <summary><c>{type:"input", data}</c>（terminal.js:127）。</summary>
    void OnInput(ITerminalView view, string text);

    /// <summary><c>{type:"inputTooLong"}</c>（terminal.js:127，&gt;1 MB 的粘贴）。</summary>
    void OnInputTooLong(ITerminalView view);

    /// <summary><c>{type:"interrupt"}</c>（terminal.js:151，Ctrl+C 被 JS 捕获）。语义等价 Ctrl+U+0003。</summary>
    void OnControl(ITerminalView view, char control);

    /// <summary><c>{type:"command"}</c>（terminal.js:169/196，双击 Ctrl 或中键）。</summary>
    void OnCommand(ITerminalView view);

    /// <summary><c>{type:"history"}</c>（terminal.js:176，Alt 单击）。</summary>
    void OnHistory(ITerminalView view);

    /// <summary><c>{type:"copy", data}</c>（terminal.js:185/194/408）。</summary>
    void OnCopy(ITerminalView view, string? selection);

    /// <summary><c>{type:"shortcut", action}</c>（terminal.js:186）。</summary>
    void OnShortcut(ITerminalView view, string action);

    /// <summary><c>{type:"draftPaste"}</c>（terminal.js:195）。</summary>
    void OnDraftPaste(ITerminalView view);

    /// <summary><c>{type:"terminalMenu", selected}</c>（terminal.js:197）。</summary>
    void OnMenu(ITerminalView view, bool hasSelection);

    /// <summary><c>{type:"paste"}</c>（terminal.js:198，请求宿主下发剪贴板内容）。</summary>
    void OnPaste(ITerminalView view);

    /// <summary><c>{type:"cwd", data}</c>（terminal.js:34，OSC 7）。</summary>
    void OnWorkingDirectory(ITerminalView view, string path);

    /// <summary><c>{type:"promptPath", user, path}</c>（terminal.js:59，提示符推断）。</summary>
    void OnPromptPath(ITerminalView view, string user, string path);

    /// <summary><c>{type:"outputAck", sequence}</c>（terminal.js:263，累积确认）。</summary>
    void OnOutputAck(ITerminalView view, long sequence);
}

/// <summary>
/// 单会话渲染通道（T1 <c>ITerminalView</c> 的最终形态）。
/// 只包含"引擎需要驱动视图"的方法；外观/文案属于渲染参数，也在本接口里，
/// 因为它们必须在视图重建后**由引擎统一重放**（否则重建后的页面回到默认主题）。
/// </summary>
public interface ITerminalView : IAsyncDisposable
{
    /// <summary>视图标识（对应 T6 的标签 id）。只用于诊断与池匹配。</summary>
    string Id { get; }

    /// <summary>重建代数：每次新页面 +1。用于断言"回放发生在重建之后"。</summary>
    int Generation { get; }

    /// <summary>当前是否在前台可见。不可见时引擎只记历史、不推流（§3.3）。</summary>
    bool IsVisible { get; }

    void Attach(ITerminalBridge bridge);

    void Detach();

    /// <summary>等待页面 <c>ready</c>（字体度量完成）。允许多次调用。</summary>
    Task ReadyAsync(CancellationToken token);

    /// <summary>发送一块 &lt;= 24KB 的 UTF-8 字节（<c>{type:"output"}</c>）。完成于消息交给渲染器队列。</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> utf8, long sequence, CancellationToken token);

    /// <summary><c>{type:"reset"}</c>：清屏 + reset 解析器（重建/新会话的第一步）。</summary>
    ValueTask ResetAsync(CancellationToken token);

    /// <summary><c>{type:"fit"}</c>：让页面重新测量并（必要时）上报 resize。</summary>
    ValueTask RequestFitAsync(CancellationToken token);

    /// <summary><c>{type:"connection", canReconnect}</c>。</summary>
    ValueTask SetConnectionAsync(bool canReconnect, CancellationToken token);

    /// <summary><c>{type:"line", data}</c>（追加一行，不经过 PTY）。</summary>
    ValueTask ShowLineAsync(string text, CancellationToken token);

    /// <summary><c>{type:"notice", data}</c>（带净化：terminal.js 会剔除控制字符）。</summary>
    ValueTask ShowNoticeAsync(string text, CancellationToken token);

    /// <summary><c>{type:"sendStatus", message}</c>（3.5 秒后自动消失）。</summary>
    ValueTask SendStatusAsync(string text, CancellationToken token);

    /// <summary><c>{type:"controlWritten", interrupt}</c>（Ctrl+C/Ctrl+D 已写入）。</summary>
    ValueTask ControlWrittenAsync(char control, CancellationToken token);

    /// <summary><c>{type:"appearance", ...}</c>（主题/字体/字号/回滚行数/右键策略）。</summary>
    ValueTask ApplyAppearanceAsync(TerminalAppearance appearance, bool canReconnect, CancellationToken token);

    /// <summary><c>{type:"language", strings}</c>（terminal.js 会用它设置标题与 Ctrl+C 提示）。</summary>
    ValueTask ApplyTextAsync(TerminalViewText text, CancellationToken token);

    void Focus();
}

/// <summary>
/// 可替换的视图槽。引擎只读 <see cref="View"/>；T6 的视图池负责
/// <see cref="Replace"/>（销毁旧视图 → 新建 → 引擎重放）。
/// </summary>
public interface ITerminalViewSlot
{
    ITerminalView? View { get; }
    int Generation { get; }
}

/// <summary>线程安全的视图槽实现（生产与测试共用）。</summary>
public sealed class TerminalViewSlot : ITerminalViewSlot
{
    private ITerminalView? view;
    private int generation;

    public ITerminalView? View => Volatile.Read(ref view);
    public int Generation => Volatile.Read(ref generation);

    /// <summary>换入新视图，返回被替换的旧视图（由调用方 DisposeAsync）。</summary>
    public ITerminalView? Replace(ITerminalView? next)
    {
        ITerminalView? previous = Interlocked.Exchange(ref view, next);
        if (next is not null) Volatile.Write(ref generation, next.Generation);
        return previous;
    }
}

/// <summary>
/// 终端外观（渲染参数，纯数据）。字段名与 <c>terminal.js:69-98</c> 的
/// <c>applyAppearance(message)</c> 一一对应；<see cref="Font"/> 在移动端**必须是</b>
/// <c>"DejaVu Sans Mono"</c>（唯一随包分发的字体，见 §2.4）。
/// </summary>
public sealed record TerminalAppearance(
    int Theme = 0,
    string Font = "DejaVu Sans Mono",
    double Size = 14,
    int Opacity = 100,
    string? Image = null,
    bool CursorBlink = true,
    int Scrollback = 6000,
    int RightClick = 0,
    bool CopyOnSelect = false,
    int MiddleClick = 0,
    bool DoubleCtrl = false,
    bool AltHistory = false);

/// <summary>终端文案（对应 <c>terminal.js:116</c> 的 <c>strings</c> 与 <c>lang</c>）。</summary>
public sealed record TerminalViewText(
    string Language,
    string Terminal,
    string Interrupt,
    string Eof,
    string InterruptHint);
