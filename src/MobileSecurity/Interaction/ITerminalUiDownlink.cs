// src/MobileSecurity/Interaction/ITerminalUiDownlink.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// UI 侧下行通道：T5 的 <see cref="ITerminalView"/> 只用 12 类下行，剩下 7 类
/// （<c>paste</c> 的驱动方、<c>copy</c>、<c>selectAll</c>、<c>clearView</c>、<c>bottom</c>、<c>find</c>、
/// <c>echoMark</c>/<c>echoFinish</c>）由 T6 使用。
/// <para>
/// 实现方是 <c>src/Mobile/Platform/Terminal/HybridWebViewTerminalView.cs</c>（T5 §2.9 的类，
/// T6 只加 <c>: ITerminalView, ITerminalUiDownlink</c> 与 8 个方法，**不改**已有方法）。
/// </para>
/// <para>
/// 硬约束：所有方法都必须在主线程排队发送（与 T5 的 <c>SendAsync</c> 同一实现），
/// 且失败不得抛到桥线程/UI 线程。
/// </para>
/// </summary>
public interface ITerminalUiDownlink
{
    /// <summary>
    /// <c>{type:"paste", data}</c>（terminal.js:479）。**唯一正确的粘贴方式**：
    /// <c>terminal.paste</c> 会在 <c>?2004h</c> 时自动包 <c>ESC[200~ … ESC[201~</c>，
    /// 直接写 PTY 会丢失 bracketed paste 保护（多行粘贴会被 shell 当成多条命令执行）。
    /// </summary>
    ValueTask PasteAsync(string text, CancellationToken token);

    /// <summary><c>{type:"copy"}</c>（terminal.js:408）：请求页面把当前选区上行回传。</summary>
    ValueTask CopySelectionAsync(CancellationToken token);

    /// <summary><c>{type:"selectAll"}</c>（terminal.js:425）。</summary>
    ValueTask SelectAllAsync(CancellationToken token);

    /// <summary><c>{type:"clearView"}</c>（terminal.js:426，只清视图不清 scrollback 之外的远端）。</summary>
    ValueTask ClearViewAsync(CancellationToken token);

    /// <summary><c>{type:"bottom"}</c>（terminal.js:427，滚到底并聚焦）。</summary>
    ValueTask ScrollToBottomAsync(CancellationToken token);

    /// <summary><c>{type:"find", data}</c>（terminal.js:429，从当前选区向上找并选中）。</summary>
    ValueTask FindAsync(string needle, CancellationToken token);

    /// <summary><c>{type:"echoMark", id, input}</c>（terminal.js:395，命令面板回显起点）。</summary>
    ValueTask EchoMarkAsync(string id, string? input, CancellationToken token);

    /// <summary><c>{type:"echoFinish"}</c>（terminal.js:393，命令面板回显终点）。</summary>
    ValueTask EchoFinishAsync(CancellationToken token);
}
