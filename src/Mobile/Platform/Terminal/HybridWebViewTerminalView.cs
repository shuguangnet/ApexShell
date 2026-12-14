// src/Mobile/Platform/Terminal/HybridWebViewTerminalView.cs（新增）
using System.Text.Json;
using System.Text.Json.Nodes;
using ApexShell.Mobile.Security;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Platform;

/// <summary>
/// <see cref="ITerminalView"/> 的 MAUI 实现：把一个 <see cref="HybridWebView"/> 包成
/// "只能发 12 类下行、只能收 15 类上行"的渲染通道。
/// <para>
/// 消息协议与桌面逐字相同（§2.2/§2.3）；唯一的跨平台差异由 T2 §5.2 的 8 行 shim 承担，
/// 本类不感知 <c>chrome.webview</c> 与 <c>window.HybridWebView</c> 的区别。
/// </para>
/// <para>
/// 线程：<c>SendRawMessage</c> 必须在主线程（T2 §4.5 已核实）；本类把所有发送封成
/// <see cref="SendAsync"/>，用 <see cref="TaskCompletionSource"/> 等到主线程真正投递完成，
/// 从而保证 <c>output</c> 块的发送顺序 == 序号顺序。
/// </para>
/// </summary>
internal sealed class HybridWebViewTerminalView : ITerminalView, ITerminalUiDownlink
{
    private readonly HybridWebView webView;
    private readonly Func<bool> isVisible;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ITerminalBridge? bridge;
    private bool disposed;

    internal HybridWebViewTerminalView(HybridWebView webView, string id, int generation, Func<bool> isVisible)
    {
        this.webView = webView ?? throw new ArgumentNullException(nameof(webView));
        this.isVisible = isVisible ?? (static () => true);
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Generation = generation;
        webView.RawMessageReceived += OnRawMessageReceived;
    }

    public string Id { get; }
    public int Generation { get; }
    public bool IsVisible => !disposed && isVisible();

    public void Attach(ITerminalBridge value) => bridge = value ?? throw new ArgumentNullException(nameof(value));
    public void Detach() => bridge = null;
    public void Focus() => _ = SendAsync(new JsonObject { ["type"] = "focus" }, CancellationToken.None);

    public Task ReadyAsync(CancellationToken token) => ready.Task.WaitAsync(token);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8, long sequence, CancellationToken token) =>
        new(SendAsync(new JsonObject
        {
            ["type"] = "output",
            ["sequence"] = sequence,
            ["data"] = utf8.IsEmpty ? "" : Convert.ToBase64String(utf8.Span),
        }, token));

    public ValueTask ResetAsync(CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "reset" }, token));

    public ValueTask RequestFitAsync(CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "fit" }, token));

    public ValueTask SetConnectionAsync(bool canReconnect, CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "connection", ["canReconnect"] = canReconnect }, token));

    public ValueTask ShowLineAsync(string text, CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "line", ["data"] = Bound(text, 8192) }, token));

    public ValueTask ShowNoticeAsync(string text, CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "notice", ["data"] = Bound(text, 8192) }, token));

    public ValueTask SendStatusAsync(string text, CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "sendStatus", ["message"] = Bound(text, 512) }, token));

    public ValueTask ControlWrittenAsync(char control, CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "controlWritten", ["interrupt"] = control == '\u0003' }, token));

    public ValueTask ApplyAppearanceAsync(TerminalAppearance appearance, bool canReconnect, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        var preferences = new JsonObject
        {
            ["CursorBlink"] = appearance.CursorBlink,
            ["Scrollback"] = Math.Clamp(appearance.Scrollback, 100, 50000),
            ["CopyOnSelect"] = appearance.CopyOnSelect,
            ["RightClick"] = appearance.RightClick,
            ["MiddleClick"] = appearance.MiddleClick,
            ["ClipboardKeys"] = false,
            ["DoubleCtrl"] = appearance.DoubleCtrl,
            ["AltHistory"] = appearance.AltHistory,
        };
        var message = new JsonObject
        {
            ["type"] = "appearance",
            ["theme"] = Math.Clamp(appearance.Theme, 0, 4),
            ["font"] = appearance.Font,
            ["size"] = Math.Clamp(appearance.Size, 6, 72),
            ["opacity"] = Math.Clamp(appearance.Opacity, 0, 100),
            ["image"] = appearance.Image,
            ["canReconnect"] = canReconnect,
            // 移动端没有 ShortcutBindings：空对象 = 不拦截任何组合键（terminal.js:178）。
            ["bindings"] = new JsonObject(),
            ["preferences"] = preferences,
        };
        return new ValueTask(SendAsync(message, token));
    }

    public ValueTask ApplyTextAsync(TerminalViewText text, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(text);
        var message = new JsonObject
        {
            ["type"] = "language",
            ["strings"] = new JsonObject
            {
                ["lang"] = text.Language,
                ["terminal"] = text.Terminal,
                ["interrupt"] = text.Interrupt,
                ["eof"] = text.Eof,
                ["interruptHint"] = text.InterruptHint,
            },
        };
        return new ValueTask(SendAsync(message, token));
    }

    public ValueTask DisposeAsync()
    {
        disposed = true;
        webView.RawMessageReceived -= OnRawMessageReceived;
        ready.TrySetCanceled();
        bridge = null;
        return ValueTask.CompletedTask;
    }

    // ── ITerminalUiDownlink（T6 增量：8 个下行） ────────────────────────────

    public ValueTask PasteAsync(string text, CancellationToken token) =>
        new(SendAsync(new JsonObject
        {
            ["type"] = "paste",
            ["data"] = Bound(text, 1_048_576),
        }, token));

    public ValueTask CopySelectionAsync(CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "copy" }, token));

    public ValueTask SelectAllAsync(CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "selectAll" }, token));

    public ValueTask ClearViewAsync(CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "clearView" }, token));

    public ValueTask ScrollToBottomAsync(CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "bottom" }, token));

    public ValueTask FindAsync(string needle, CancellationToken token) =>
        new(SendAsync(new JsonObject
        {
            ["type"] = "find",
            ["data"] = Bound(Sanitize(needle), 256),
        }, token));

    public ValueTask EchoMarkAsync(string id, string? input, CancellationToken token)
    {
        var message = new JsonObject
        {
            ["type"] = "echoMark",
            ["id"] = Bound(id, 64),
        };
        if (input is not null) message["input"] = Bound(input, 8192);
        return new(SendAsync(message, token));
    }

    public ValueTask EchoFinishAsync(CancellationToken token) =>
        new(SendAsync(new JsonObject { ["type"] = "echoFinish" }, token));

    private static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (char value in text)
            if (!char.IsControl(value) || value == '\t') builder.Append(value);
        return builder.ToString();
    }

    // ── 接收 ────────────────────────────────────────────────────────────────

    private void OnRawMessageReceived(object? sender, HybridWebViewRawMessageReceivedEventArgs e)
    {
        if (disposed) return;
        JsonDocument document;
        try { document = JsonDocument.Parse(e.Message); }
        catch (JsonException) { return; }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("type", out JsonElement typeValue) ||
                typeValue.ValueKind != JsonValueKind.String) return;
            string type = typeValue.GetString() ?? "";

            ITerminalBridge? current = bridge;     // 快照：回调期间 Attach/Detach 不应影响本次分发。
            switch (type)
            {
                case "ready":
                    ready.TrySetResult();
                    current?.OnReady(this);
                    break;
                case "resize":
                    if (ReadSize(root) is { } size) current?.OnResize(this, size);
                    break;
                case "input":
                    if (ReadString(root, "data") is { } input) current?.OnInput(this, input);
                    break;
                case "inputTooLong":
                    current?.OnInputTooLong(this);
                    break;
                case "interrupt":
                    current?.OnControl(this, '\u0003');
                    break;
                case "command":
                    current?.OnCommand(this);
                    break;
                case "history":
                    current?.OnHistory(this);
                    break;
                case "copy":
                    current?.OnCopy(this, ReadString(root, "data"));
                    break;
                case "shortcut":
                    if (ReadString(root, "action") is { } action) current?.OnShortcut(this, action);
                    break;
                case "draftPaste":
                    current?.OnDraftPaste(this);
                    break;
                case "terminalMenu":
                    current?.OnMenu(this, ReadBool(root, "selected"));
                    break;
                case "paste":
                    current?.OnPaste(this);
                    break;
                case "cwd":
                    if (ReadString(root, "data") is { } cwd) current?.OnWorkingDirectory(this, cwd);
                    break;
                case "promptPath":
                    {
                        string? user = ReadString(root, "user");
                        string? path = ReadString(root, "path");
                        if (user is not null && path is not null) current?.OnPromptPath(this, user, path);
                        break;
                    }
                case "outputAck":
                    if (ReadLong(root, "sequence") is { } sequence) current?.OnOutputAck(this, sequence);
                    break;
                default:
                    break;   // 未知类型：丢弃（前向兼容；绝不抛到桥线程）。
            }
        }
    }

    // ── 发送 ────────────────────────────────────────────────────────────────

    private Task SendAsync(JsonObject message, CancellationToken token)
    {
        if (disposed) return Task.CompletedTask;
        string json = message.ToJsonString();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                if (!disposed) webView.SendRawMessage(json);
                completion.TrySetResult();
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        });
        return completion.Task.WaitAsync(token);
    }

    private static string Bound(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max];
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static long? ReadLong(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long number) ? number : null;

    private static TerminalSize? ReadSize(JsonElement root)
    {
        long? columns = ReadLong(root, "cols");
        long? rows = ReadLong(root, "rows");
        long? width = ReadLong(root, "width");
        long? height = ReadLong(root, "height");
        if (columns is null || rows is null || width is null || height is null) return null;
        return TerminalSizeGuard.TryFromJson(columns.Value, rows.Value, width.Value, height.Value, out TerminalSize size)
            ? size : null;
    }
}
