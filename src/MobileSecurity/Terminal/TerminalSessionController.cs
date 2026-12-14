// src/MobileSecurity/Terminal/TerminalSessionController.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum TerminalSessionState
{
    Idle,
    Connecting,
    Connected,
    Recovering,
    Disconnected,
    Failed,
}

/// <summary>
/// T6（触控工具栏/命令面板/剪贴板/标签 UI）的接缝。T5 **不实现**任何 UI，
/// 只把 15 类上行消息中"不属于终端引擎"的那些转成这里的调用。
/// </summary>
public interface ITerminalUiCommands
{
    void ShowCopy(string selection);
    void ShowCommand();
    void ShowHistory();
    void ShowDraftPaste();
    void ShowPaste();
    void ShowTerminalMenu(bool hasSelection);
    void ShowInputRejected();
    void RunShortcut(string action);
    void UpdateWorkingDirectory(string path);
    void UpdatePromptPath(string user, string path);
}

/// <summary>
/// 单会话终端引擎。职责边界（与 T6 的分工写死在这里）：
/// <list type="bullet">
/// <item>**做**：连接/断开/状态机、输入排队与拒绝提示、控制字符、resize 同步、
///       输出背压、历史回放、视图重建后的恢复、外观/文案的重放；</item>
/// <item>**不做**：触控工具栏、软键盘、双指缩放、长按菜单、标签栏、剪贴板读写、
///       主机指纹弹窗（只调用 <see cref="ITerminalHostKeyPrompt"/>）。</item>
/// </list>
/// </summary>
public sealed class TerminalSessionController : ITerminalBridge, IAsyncDisposable
{
    private readonly ITerminalChannelFactory factory;
    private readonly TerminalViewSlot slot;
    private readonly Func<HostIdentity, string?, CancellationToken, HostKeyDecision> hostKeyDecision;
    private readonly ISshCredentials? credentials;
    private readonly ITerminalUiCommands? ui;
    private readonly Func<string, string> translate;
    private readonly TerminalOutputPump pump;
    private readonly TerminalResizeCoordinator resize;
    private readonly object gate = new();

    // 尺寸变更串行门：SIGWINCH 脉冲与真实 resize 不能交错，否则第二次 Resize
    // 会覆盖 TerminalInputQueue 里尚未被 WriteInputAsync 取走的 pendingSize。
    private readonly SemaphoreSlim resizeGate = new(1, 1);
    private static readonly TimeSpan ResizePulseGap = TimeSpan.FromMilliseconds(60);

    private CancellationTokenSource? lifetime;
    private ITerminalChannel? channel;
    private Task? resizeLoop;
    private TerminalSessionState state = TerminalSessionState.Idle;
    private TerminalSize size = TerminalSize.Default;
    private TerminalAppearance appearance = new();
    private TerminalViewText? text;
    private bool viewVisible = true;
    private bool disposed;
    private Exception? lastError;

    public TerminalSessionController(
        ITerminalChannelFactory factory,
        TerminalViewSlot slot,
        Func<HostIdentity, string?, CancellationToken, HostKeyDecision> hostKeyDecision,
        ISshCredentials? credentials = null,
        ITerminalUiCommands? ui = null,
        Func<string, string>? translate = null,
        TerminalOutputPumpOptions? options = null)
    {
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.slot = slot ?? throw new ArgumentNullException(nameof(slot));
        this.hostKeyDecision = hostKeyDecision ?? throw new ArgumentNullException(nameof(hostKeyDecision));
        this.credentials = credentials;
        this.ui = ui;
        this.translate = translate ?? static value => value;
        pump = new TerminalOutputPump(slot, options, RecoverAsync);
        resize = new TerminalResizeCoordinator();
        if (slot.View is { } existing) existing.Attach(this);
    }

    public TerminalSessionState State { get { lock (gate) return state; } }

    /// <summary>已应用到 PTY 的尺寸。</summary>
    public TerminalSize Size { get { lock (gate) return size; } }

    public bool ViewVisible { get { lock (gate) return viewVisible; } }
    public TerminalOutputPump Pump => pump;

    /// <summary>T6 工具栏在编码方向键前读取（DECCKM）。</summary>
    public bool ApplicationCursorKeys => pump.History.ApplicationCursorKeys;

    /// <summary>T10 最近一次失败原因（未失败/已重连/已正常结束时为 null）。</summary>
    public Exception? LastError { get { lock (gate) return lastError; } }

    /// <summary>T8/T9/T10 当前通道的只读 SFTP/监控锚点。</summary>
    public ITerminalSftpAnchor? Anchor { get { lock (gate) return channel as ITerminalSftpAnchor; } }

    /// <summary>状态变化通知（在调用线程上触发；T6 需自行切回主线程）。</summary>
    public event Action<TerminalSessionState>? StateChanged;

    /// <summary>T7：用户向 PTY 写入输入事件（在调用线程上触发，订阅方不得在此触碰 UI）。</summary>
    public event Action? UserInputSent;

    // ── 连接 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 连接。**全链路 async/await**：禁止调用方用 <c>.Result/.Wait()</c> 阻塞，
    /// 否则主机指纹确认（SSH.NET 传输线程同步等 UI）会与 UI 线程互锁。
    /// </summary>
    public async Task ConnectAsync(TerminalConnectionRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(TerminalSessionController));
            if (state is TerminalSessionState.Connecting or TerminalSessionState.Connected)
                throw new InvalidOperationException(translate("终端已在连接或已连接。"));
        }

        MobileAvailability availability = ConnectionCapabilities.Check(request.Server, request.Workspace);
        if (!availability.CanConnect)
        {
            SetState(TerminalSessionState.Failed);
            await ShowStatusAsync(translate(availability.ReasonKey ?? "此连接在移动端不可用。"), token)
                .ConfigureAwait(false);
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        ITerminalChannel? replaced;
        CancellationTokenSource? previousLifetime;
        lock (gate)
        {
            previousLifetime = lifetime;
            lifetime = cts;
            replaced = channel;
            channel = null;
            lastError = null;
            state = TerminalSessionState.Connecting;
        }
        previousLifetime?.Cancel();
        previousLifetime?.Dispose();
        replaced?.Dispose();
        StateChanged?.Invoke(TerminalSessionState.Connecting);

        pump.Clear();
        pump.Resume();
        ITerminalView? view = slot.View;
        view?.Attach(this);

        try
        {
            if (view is null) throw new InvalidOperationException(translate("终端页面尚未创建。"));
            await view.ReadyAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(20), cts.Token).ConfigureAwait(false);

            TerminalSize initial = resize.Latest;
            ITerminalChannel opened = await factory.OpenAsync(request, initial, Approve(cts.Token), cts.Token)
                .ConfigureAwait(false);
            lock (gate)
            {
                if (disposed || !ReferenceEquals(lifetime, cts))
                {
                    opened.Dispose();
                    return;
                }
                channel = opened;
                size = initial;
                state = TerminalSessionState.Connected;
            }
            StateChanged?.Invoke(TerminalSessionState.Connected);

            await pump.ReplayAsync(TerminalReplay.Empty, cts.Token).ConfigureAwait(false);
            await ApplyViewConfigurationAsync(cts.Token).ConfigureAwait(false);
            await ShowLineAsync(translate("连接主机成功"), cts.Token).ConfigureAwait(false);

            if (request.RememberSecret && request.Secret.Length > 0 && credentials is not null)
            {
                try { credentials.Save(request.Server, request.Secret); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or System.ComponentModel.Win32Exception)
                {
                    await ShowStatusAsync(translate("本次登录凭据未能保存。"), cts.Token).ConfigureAwait(false);
                }
            }

            StartResizeLoop(cts.Token);
            _ = ReadLoopAsync(opened, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetState(TerminalSessionState.Disconnected);
        }
        catch (Exception error)
        {
            await FailAsync(error, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>断开（T6 的"断开"按钮）。幂等。</summary>
    public async Task DisconnectAsync()
    {
        ITerminalChannel? current;
        CancellationTokenSource? cts;
        lock (gate)
        {
            current = channel;
            channel = null;
            cts = lifetime;
            lifetime = null;
            lastError = null;
            state = TerminalSessionState.Disconnected;
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        current?.Dispose();
        cts?.Dispose();
        StateChanged?.Invoke(TerminalSessionState.Disconnected);
        await ShowNoticeAsync(translate("连接已断开"), CancellationToken.None).ConfigureAwait(false);
    }

    // ── 输入 / 控制字符 / 键序 ──────────────────────────────────────────────

    /// <summary>
    /// 发送一段文本（T6 的"粘贴/草稿"）。与 xterm 的 <c>onData</c> 走同一条
    /// <c>TerminalSession.TrySend</c>，因此共享 1M 字符 / 4096 消息的队列上限。
    /// </summary>
    public Task SendTextAsync(string text, CancellationToken token)
    {
        if (string.IsNullOrEmpty(text)) return Task.CompletedTask;
        ITerminalChannel? current;
        lock (gate) current = channel;
        if (current is null) return ShowStatusAsync(translate("连接已断开"), token);
        if (!current.TrySend(text))
            return ShowStatusAsync(translate("输入过长、队列已满或连接已断开，本次输入未发送。"), token);
        UserInputSent?.Invoke();
        return Task.CompletedTask;
    }

    /// <summary>
    /// 发送键序列（T6 工具栏的 Esc/Tab/方向键/F 键）。**不经过 WebView**，直接写 PTY：
    /// xterm 只需要接收远端的回显，不需要知道"是谁按的键"。序列由
    /// <see cref="TerminalKeyEncoder"/> 按 <see cref="AnsiScreenTracker.ApplicationCursorKeys"/> 生成。
    /// </summary>
    public Task SendKeysAsync(string sequence, CancellationToken token) => SendTextAsync(sequence, token);

    /// <summary>Ctrl+C / Ctrl+D。完成后下发 <c>controlWritten</c>（与桌面 <c>SendControl</c> 同构）。</summary>
    public async Task SendControlAsync(char control, CancellationToken token)
    {
        if (control is not ('\u0003' or '\u0004'))
            throw new ArgumentOutOfRangeException(nameof(control), control, "只允许 Ctrl+C 或 Ctrl+D。");
        ITerminalChannel? current;
        lock (gate) current = channel;
        if (current is null)
        {
            await ShowStatusAsync(translate("连接已断开"), token).ConfigureAwait(false);
            return;
        }
        try
        {
            await current.SendControlAsync(control).WaitAsync(token).ConfigureAwait(false);
            UserInputSent?.Invoke();
            if (slot.View is { } view)
                await view.ControlWrittenAsync(control, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ShowStatusAsync(translate("控制字符未能发送。"), token).ConfigureAwait(false);
        }
    }

    // ── 渲染配置 / 可见性 ───────────────────────────────────────────────────

    /// <summary>
    /// 应用外观与文案。控制器会记住最后一份，视图重建后自动重放（否则新页面回到默认主题）。
    /// </summary>
    public async Task ConfigureAsync(TerminalAppearance? newAppearance, TerminalViewText? newText,
        CancellationToken token)
    {
        lock (gate)
        {
            if (newAppearance is not null) appearance = newAppearance;
            if (newText is not null) text = newText;
        }
        await ApplyViewConfigurationAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// T6 在标签切换/前后台切换时调用。不可见 → 暂停推流只记历史；
    /// 恢复可见 → 用历史快照追赶（一次 reset + N 块 output），保证不丢屏。
    /// </summary>
    public async Task SetViewVisibleAsync(bool visible, CancellationToken token)
    {
        lock (gate) viewVisible = visible;
        if (visible)
        {
            if (slot.View is null) return;
            pump.Suspend();
            try { await pump.ReplayAsync(pump.History.Snapshot(), token).ConfigureAwait(false); }
            finally { pump.Resume(); }
        }
        else
        {
            pump.Suspend();
        }
    }

    /// <summary>T6 的视图池在换入新视图后调用：等 ready → 回放历史 → 重放外观 → 脉冲 SIGWINCH。</summary>
    public async Task RebuildAsync(ITerminalView view, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(view);
        ITerminalView? previous = slot.Replace(view);
        view.Attach(this);
        SetState(TerminalSessionState.Recovering);
        try
        {
            await view.ReadyAsync(token).WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            await pump.ReplayAsync(pump.History.Snapshot(), token).ConfigureAwait(false);
            await ApplyViewConfigurationAsync(token).ConfigureAwait(false);
            // 全屏应用（vim/top）不会因为 xterm 重建而重绘；发一次 SIGWINCH 脉冲让它自绘。
            // 必须 await：脉冲内部有两次真实 window-change（间隔 60ms），fire-and-forget 会被
            // TerminalInputQueue.Resize 的 pendingSize 覆盖（阻断项 3）。
            if (pump.History.InAlternateScreen) await PulseResizeAsync(token).ConfigureAwait(false);
            pump.Resume();
            SetState(TerminalSessionState.Connected);
        }
        catch (Exception)
        {
            SetState(TerminalSessionState.Failed);
            throw;
        }
        finally
        {
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ── ITerminalBridge（15 类上行） ────────────────────────────────────────

    public void OnReady(ITerminalView view) { /* ready 由 view.ReadyAsync 直接等待，这里只为诊断留钩子。 */ }

    public void OnResize(ITerminalView view, TerminalSize measured) =>
        resize.Offer(measured.Columns, measured.Rows, measured.Width, measured.Height, out _);

    public void OnInput(ITerminalView view, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (value is "\u0003" or "\u0004")
        {
            _ = SendControlAsync(value[0], CancellationToken.None);
            return;
        }
        ITerminalChannel? current;
        lock (gate) current = channel;
        if (current is null || !current.TrySend(value)) ui?.ShowInputRejected();
        else UserInputSent?.Invoke();
    }

    public void OnControl(ITerminalView view, char control) => _ = SendControlAsync(control, CancellationToken.None);

    public void OnOutputAck(ITerminalView view, long sequence) => pump.Acknowledge(sequence);

    public void OnCopy(ITerminalView view, string? selection)
    {
        if (!string.IsNullOrEmpty(selection)) ui?.ShowCopy(selection);
    }

    public void OnShortcut(ITerminalView view, string action) => ui?.RunShortcut(action);
    public void OnCommand(ITerminalView view) => ui?.ShowCommand();
    public void OnHistory(ITerminalView view) => ui?.ShowHistory();
    public void OnDraftPaste(ITerminalView view) => ui?.ShowDraftPaste();
    public void OnPaste(ITerminalView view) => ui?.ShowPaste();
    public void OnMenu(ITerminalView view, bool hasSelection) => ui?.ShowTerminalMenu(hasSelection);
    public void OnInputTooLong(ITerminalView view) => ui?.ShowInputRejected();
    public void OnPromptPath(ITerminalView view, string user, string path) => ui?.UpdatePromptPath(user, path);
    public void OnWorkingDirectory(ITerminalView view, string path) => ui?.UpdateWorkingDirectory(path);

    // ── 内部 ────────────────────────────────────────────────────────────────

    private Func<HostIdentity, string?, HostKeyDecision> Approve(CancellationToken token) =>
        (identity, previous) => hostKeyDecision(identity, previous, token);

    private async Task ReadLoopAsync(ITerminalChannel opened, CancellationToken token)
    {
        try
        {
            await opened.ReadAsync(bytes => pump.WriteAsync(bytes, token), token).ConfigureAwait(false);
            if (!token.IsCancellationRequested) await OnSessionEndedAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (token.IsCancellationRequested &&
                                      error is OperationCanceledException or ObjectDisposedException or IOException) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) await FailAsync(error, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task OnSessionEndedAsync()
    {
        ITerminalChannel? current;
        lock (gate)
        {
            current = channel;
            channel = null;
            lastError = null;
            state = TerminalSessionState.Disconnected;
        }
        current?.Dispose();
        StateChanged?.Invoke(TerminalSessionState.Disconnected);
        await ShowNoticeAsync(translate("SSH 会话已结束。"), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task FailAsync(Exception error, CancellationToken token)
    {
        ITerminalChannel? current;
        lock (gate)
        {
            current = channel;
            channel = null;
            lastError = error;
            state = TerminalSessionState.Failed;
        }
        current?.Dispose();
        StateChanged?.Invoke(TerminalSessionState.Failed);
        string message = error is HostPinException pin ? pin.Message : error.Message;
        await ShowNoticeAsync(translate("SSH 连接中断。") + " " + message, token).ConfigureAwait(false);
    }

    private void StartResizeLoop(CancellationToken token)
    {
        Task loop = Task.Run(() => ResizeLoopAsync(token), CancellationToken.None);
        lock (gate) resizeLoop = loop;
    }

    private async Task ResizeLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await resize.WaitForChangeAsync(token).ConfigureAwait(false);
                while (true)
                {
                    TerminalSize applied;
                    lock (gate) applied = size;
                    TerminalSize? next = await resize.SettleAsync(applied, token).ConfigureAwait(false);
                    if (next is not { } accepted) break;

                    // 与 SIGWINCH 脉冲串行：脉冲进行中不应用新尺寸，避免两条 window-change 交错。
                    await resizeGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        ITerminalChannel? current;
                        lock (gate)
                        {
                            size = accepted;
                            current = channel;
                        }
                        current?.Resize(accepted);
                    }
                    finally
                    {
                        resizeGate.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>视图重建/ACT 超时后的恢复编排（由 <see cref="TerminalOutputPump"/> 回调）。</summary>
    private async Task RecoverAsync(TerminalRecoveryReason reason, CancellationToken token)
    {
        pump.Suspend();
        TerminalSessionState previous = State;
        SetState(TerminalSessionState.Recovering);
        try
        {
            ITerminalView? view = slot.View;
            if (view is null) throw new InvalidOperationException(translate("终端页面尚未创建。"));
            await view.ReadyAsync(token).WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            await pump.ReplayAsync(pump.History.Snapshot(), token).ConfigureAwait(false);
            await ApplyViewConfigurationAsync(token).ConfigureAwait(false);
            if (reason is TerminalRecoveryReason.StalledRenderer or TerminalRecoveryReason.ViewLost)
                await PulseResizeAsync(token).ConfigureAwait(false);   // 让 vim/top 重绘（SIGWINCH 脉冲）
            pump.Resume();
            SetState(previous == TerminalSessionState.Connected ? TerminalSessionState.Connected : previous);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            SetState(TerminalSessionState.Failed);
            await ShowStatusAsync(translate("终端页面无法恢复，请切换到其他标签后重试。"), token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// SIGWINCH 脉冲：先把行数减 1，**等待 60ms**（让 Core 的单写者把第一条 window-change
    /// 真正发出去），再恢复原尺寸。全屏应用收到两次不同的 window-change 后会重绘整屏，
    /// 这是 WebView 重建后"无感恢复"的最后一环。
    /// <para>
    /// 为什么必须异步等：<c>TerminalInputQueue.Resize</c>（`TerminalInputQueue.cs:56-64`）只做
    /// <c>pendingSize = size</c>；连续两次同步调用会让第二次在纳秒内覆盖第一次，最终只发出
    /// 一条"与原尺寸相同"的 window-change → 内核不产生 SIGWINCH → vim/top 不重绘（阻断项 3）。
    /// </para>
    /// <para>有 pending 的真实 resize 时跳过脉冲：<see cref="TerminalResizeCoordinator"/> 会发一次
    /// 真实变化，本身就产生 SIGWINCH。</para>
    /// <para>待真机实测（§5.5 的 M-V5）：部分 TUI 会因两次 resize 清屏一次，视觉上是"闪一下"。</para>
    /// </summary>
    private async Task PulseResizeAsync(CancellationToken token)
    {
        await resizeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ITerminalChannel? current;
            TerminalSize currentSize;
            lock (gate)
            {
                current = channel;
                currentSize = size;
            }
            if (current is null || currentSize.Rows <= TerminalSizeGuard.MinRows) return;
            if (resize.Latest != currentSize) return;   // 真实 resize 在路上，交给 ResizeLoop

            current.Resize(new TerminalSize(currentSize.Columns, currentSize.Rows - 1,
                currentSize.Width, currentSize.Height));
            await Task.Delay(ResizePulseGap, token).ConfigureAwait(false);
            current.Resize(currentSize);
            // 第二条也留出落地时间，避免紧接着的真实 resize 与它合并。
            await Task.Delay(ResizePulseGap, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 会话结束/页面销毁：脉冲未完成是安全的，下一次连接会从真实 resize 重建。
        }
        finally
        {
            resizeGate.Release();
        }
    }

    private async Task ApplyViewConfigurationAsync(CancellationToken token)
    {
        ITerminalView? view = slot.View;
        if (view is null) return;
        TerminalViewText? snapshotText;
        TerminalAppearance snapshotAppearance;
        lock (gate)
        {
            snapshotText = text;
            snapshotAppearance = appearance;
        }
        if (snapshotText is not null) await view.ApplyTextAsync(snapshotText, token).ConfigureAwait(false);
        await view.ApplyAppearanceAsync(snapshotAppearance, CanReconnect, token).ConfigureAwait(false);
    }

    private bool CanReconnect
    {
        get
        {
            lock (gate) return !disposed && state is TerminalSessionState.Idle or TerminalSessionState.Disconnected
                or TerminalSessionState.Failed;
        }
    }

    private Task ShowLineAsync(string message, CancellationToken token) =>
        slot.View is { } view ? view.ShowLineAsync(message, token).AsTask() : Task.CompletedTask;

    private Task ShowNoticeAsync(string message, CancellationToken token) =>
        slot.View is { } view ? view.ShowNoticeAsync(message, token).AsTask() : Task.CompletedTask;

    private Task ShowStatusAsync(string message, CancellationToken token) =>
        slot.View is { } view ? view.SendStatusAsync(message, token).AsTask() : Task.CompletedTask;

    private void SetState(TerminalSessionState next)
    {
        lock (gate) state = next;
        StateChanged?.Invoke(next);
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        ITerminalChannel? current;
        CancellationTokenSource? cts;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            loop = resizeLoop;
            resizeLoop = null;
            current = channel;
            channel = null;
            cts = lifetime;
            lifetime = null;
            lastError = null;
            state = TerminalSessionState.Disconnected;
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        current?.Dispose();
        pump.Close();
        cts?.Dispose();
        if (loop is not null) await Task.WhenAny(loop, Task.Delay(250)).ConfigureAwait(false);
        slot.View?.Detach();
        StateChanged?.Invoke(TerminalSessionState.Disconnected);
    }
}
