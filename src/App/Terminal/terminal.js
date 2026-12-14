"use strict";

// Desktop WebView2 already provides chrome.webview and never loads HybridWebView.js; the mobile page provides window.HybridWebView.
const hybrid = window.HybridWebView;
const parseHybrid = text => { try { return JSON.parse(text); } catch { return text; } };
if (hybrid) try { (window.chrome ??= {}).webview = {
    postMessage: message => hybrid.SendRawMessage(JSON.stringify(message)),
    addEventListener: (type, listener) => window.addEventListener("HybridWebViewMessageReceived",
        event => listener({ data: parseHybrid(event.detail.message) }))
}; } catch { /* M5: host refuses to expose chrome.webview; switch to the receiver-replacement variant. */ }
const surface = document.getElementById("terminal");
const terminal = new Terminal({
    cursorBlink: true,
    convertEol: false,
    fontFamily: 'Cascadia Mono, Consolas, "Microsoft YaHei UI", monospace',
    fontSize: 14,
    lineHeight: 1.0,
    scrollback: 6000,
    allowTransparency: true,
    minimumContrastRatio: 4.5,
    theme: {
        background: "#ffffff", foreground: "#1d3048", cursor: "#215fe1", cursorAccent: "#ffffff",
        selectionBackground: "#c9deff", selectionInactiveBackground: "#e2ebf7",
        black: "#172338", red: "#bd2442", green: "#087956", yellow: "#925209", blue: "#1d54c3",
        magenta: "#8837a2", cyan: "#006d85", white: "#657994",
        brightBlack: "#677891", brightRed: "#ce3353", brightGreen: "#008260", brightYellow: "#975b10",
        brightBlue: "#205ee1", brightMagenta: "#9550bc", brightCyan: "#047c90", brightWhite: "#aab6c7"
    }
});
const fit = new FitAddon.FitAddon();
terminal.loadAddon(fit);
terminal.open(surface);
terminal.parser.registerOscHandler(52, () => true);
terminal.parser.registerOscHandler(7, data => {
    try {
        if (!data.startsWith("file://")) return true;
        const prefix = "file://ssh-workbench.local";
        const path = data.startsWith(prefix + "/") ? data.slice(prefix.length) : decodeURIComponent(new URL(data).pathname);
        if (path.startsWith("/") && path.length < 8192 && !/[\x00-\x1f\x7f]/.test(path))
        {
            explicitPath = true;
            chrome.webview.postMessage({ type: "cwd", data: path });
        }
    } catch { /* Some remote shells emit non-URI path notifications. */ }
    return true;
});
// Observe the fully rendered prompt, not the command typed by the user. Never send shell input here.
let promptTimer;
let explicitPath = false;
function schedulePromptCheck() {
    clearTimeout(promptTimer);
    if (explicitPath) return;
    promptTimer = setTimeout(() => {
        const buffer = terminal.buffer.active;
        if (explicitPath || buffer.type !== "normal") return;
        let row = buffer.baseY + buffer.cursorY;
        let line = buffer.getLine(row);
        if (!line || line.translateToString(true,buffer.cursorX).trim()) return;
        let prompt = line.translateToString(false,0,buffer.cursorX);
        while (line.isWrapped && row > 0 && prompt.length < 8192) {
            line = buffer.getLine(--row);
            if (!line) return;
            prompt = line.translateToString(false) + prompt;
        }
        const match = /^(?:\([^()\r\n]{1,80}\)\s*)?([a-zA-Z0-9._-]+)@[^:\s]+:\s*(~(?:\/[^\r\n]*)?|\/[^\r\n]*)[#$]\s*$/u.exec(prompt);
        if (match && match[2].length < 8192)
            chrome.webview.postMessage({type:"promptPath",user:match[1],path:match[2]});
    }, 65);
}
const light = { ...terminal.options.theme };
const dark = {
    ...light, foreground: "#dce7fb", cursor: "#82b9ff", cursorAccent: "#101621",
    selectionBackground: "#415577", black: "#101827", red: "#ff8a99", green: "#74dfa8",
    yellow: "#ffd37b", blue: "#82b5ff", magenta: "#d399fb", cyan: "#60d8e3", white: "#e5ecf8",
    brightBlack: "#a3b0c6", brightRed: "#ffa5a9", brightGreen: "#98edb8", brightYellow: "#ffe4a8",
    brightBlue: "#abcfff", brightMagenta: "#e3bbff", brightCyan: "#94edf6", brightWhite: "#ffffff"
};
// FinalShell 4.5.12 FirefoxDev palette, including the 8 bright ANSI colors.
const classic = {
    background: "#0e1011", foreground: "#7c8fa4", cursor: "#708284", cursorAccent: "#0e1011",
    selectionBackground: "#163c61", selectionInactiveBackground: "#163c61",
    black: "#002831", red: "#e63853", green: "#5eb83c", yellow: "#a57706",
    blue: "#359ddf", magenta: "#d75cff", cyan: "#4b73a2", white: "#dcdcdc",
    brightBlack: "#001e27", brightRed: "#e1003f", brightGreen: "#1d9000", brightYellow: "#cd9409",
    brightBlue: "#006fc0", brightMagenta: "#a200da", brightCyan: "#005794", brightWhite: "#e2e2e2"
};
let prefs = {};
let shortcutMap = {};
let canReconnect = false;
function applyAppearance(message) {
    prefs = message.preferences || {};
    shortcutMap = message.bindings || {};
    canReconnect = message.canReconnect === true;
    terminal.options.cursorBlink = prefs.CursorBlink !== false;
    terminal.options.scrollback = Math.max(100, Math.min(50000, prefs.Scrollback || 6000));
    const background = ["#ffffff", "#faf6eb", "#13243a", "#111418", classic.background][message.theme] || "#ffffff";
    const theme = message.theme === 4 ? classic : message.theme >= 2 ? dark : light;
    // xterm's contrast correction would silently replace the original ANSI shades.
    terminal.options.minimumContrastRatio = theme === classic ? 1 : 4.5;
    terminal.options.fontFamily = '"' + message.font.replace(/["\\]/g, "") + '", Consolas, "Microsoft YaHei UI", monospace';
    terminal.options.fontSize = message.size;
    terminal.options.lineHeight = message.font === "DejaVu Sans Mono" ? 1.0 : 1.08;
    terminal.options.theme = { ...theme, background: message.image ? "#00000000" : background };
    document.body.style.backgroundColor = background;
    document.body.style.backgroundImage = message.image ? 'url("' + message.image + '")' : "none";
    document.body.style.backgroundSize = "cover";
    document.body.style.backgroundPosition = "center";
    surface.style.backgroundColor = message.image
        ? background + Math.round(255 * (1 - message.opacity / 100)).toString(16).padStart(2, "0") : background;
    terminal.element.querySelector(".xterm-viewport").style.scrollbarColor = (message.theme === 4 ? "#f5f5f5 " : message.theme >= 2 ? "#4b6683 " : "#c2cede ") + background;
    scheduleFit(true);
}

let strings = { interrupt: "已发送 Ctrl+C", eof: "已发送 Ctrl+D", interruptHint: "已发送 Ctrl+C。若仍在等待新密码，按 Ctrl+U 清空，再按 Ctrl+D 结束输入。" };
let interruptSent = false;
const controlStatus = document.getElementById("control-status");
let clearControlTimer;
function refreshControlHint() {
    if (controlStatus.hidden || !interruptSent) return;
    // Only display guidance. Never infer an action or send another control byte from terminal output.
    const buffer = terminal.buffer.active;
    const line = buffer.getLine(buffer.baseY + buffer.cursorY)?.translateToString(true) ?? "";
    controlStatus.textContent = /(?:new (?:unix )?password|新密码|新口令)[:：]\s*$/iu.test(line)
        ? strings.interruptHint : strings.interrupt;
}
function clearControlStatus() {
    clearTimeout(clearControlTimer);
    controlStatus.hidden = true;
}

terminal.onData(data => {
    finishPreviousEcho();
    clearControlStatus();
    // Preserve one paste as one queue item. Never submit only a prefix when the queue fills.
    chrome.webview.postMessage(data.length > 1048576 ? { type: "inputTooLong" } : { type: "input", data });
});

let lastCtrlRelease = -Infinity;
let ctrlDownAlone = false;
let altAlone = false;
function resetChord() {
    ctrlDownAlone = false;
    lastCtrlRelease = -Infinity;
    altAlone = false;
}
terminal.textarea.addEventListener("blur", resetChord);
// Intercept before xterm, browser copy and IME processing. Don't let xterm send a second ETX.
window.addEventListener("keydown", event => {
    if (!event.ctrlKey || event.altKey || event.shiftKey || event.metaKey || event.getModifierState("AltGraph")) return;
    const interrupt = event.code === "KeyC" || event.keyCode === 67 || event.key === "c" || event.key === "C";
    // Some IMEs supply VK_PROCESSKEY (229) instead of a Latin keyCode. Normal keystrokes
    // continue through xterm, including the application's cursor and keypad modes.
    const vk = /^Key[DKMUZ]$/.test(event.code) ? event.code.charCodeAt(3) : 0;
    if (!interrupt && (!vk || event.keyCode !== 229 || shortcutMap[512 + vk])) return;
    resetChord();
    event.preventDefault();
    event.stopImmediatePropagation();
    if (event.repeat) return;
    if (interrupt) chrome.webview.postMessage({ type: "interrupt" });
    else terminal.input(String.fromCharCode(vk - 64), true);
}, true);
terminal.attachCustomKeyEventHandler(event => {
    if (event.type === "keydown" && !event.repeat) {
        altAlone = prefs.AltHistory !== false && event.key === "Alt" && !event.ctrlKey && !event.shiftKey;
        if (event.key === "Control") {
            ctrlDownAlone = prefs.DoubleCtrl !== false && !event.altKey && !event.shiftKey && !event.metaKey;
        } else {
            ctrlDownAlone = false;
            lastCtrlRelease = -Infinity;
        }
    }
    if (event.type === "keyup" && event.key === "Control" && ctrlDownAlone) {
        ctrlDownAlone = false;
        const now = performance.now();
        if (now - lastCtrlRelease < 420) {
            lastCtrlRelease = -Infinity;
            chrome.webview.postMessage({ type: "command" });
            return false;
        }
        lastCtrlRelease = now;
    }
    if (event.type === "keyup" && event.key === "Alt" && altAlone) {
        altAlone = false;
        chrome.webview.postMessage({ type: "history" });
        return false;
    }
    if (event.type !== "keydown" || event.isComposing || event.metaKey || event.getModifierState("AltGraph")) return true;
    const modifiers = (event.altKey ? 1 : 0) | (event.ctrlKey ? 2 : 0) | (event.shiftKey ? 4 : 0);
    const action = shortcutMap[modifiers * 256 + event.keyCode];
    if (!action || (action === "reconnect" && !canReconnect)) return true;
    event.preventDefault();
    if (!event.repeat) {
        if (action === "copy") chrome.webview.postMessage({ type: "copy", data: terminal.getSelection() });
        else chrome.webview.postMessage({ type: "shortcut", action });
    }
    return false;
});

function mouseAction(action) {
    if (action === 1) {
        const selected = terminal.getSelection();
        if (selected) chrome.webview.postMessage({ type: "copy", data: selected });
    } else if (action === 2) chrome.webview.postMessage({ type: "draftPaste" });
    else if (action === 3) chrome.webview.postMessage({ type: "command" });
    else if (action === 4) chrome.webview.postMessage({ type: "terminalMenu", selected: terminal.hasSelection() });
    else if (action === 5) chrome.webview.postMessage({ type: "paste" });
}
surface.addEventListener("contextmenu", event => {
    event.preventDefault();
    mouseAction(event.shiftKey ? 4 : prefs.RightClick);
});
surface.addEventListener("mousedown", event => {
    if (event.button === 1 && prefs.MiddleClick) {
        event.preventDefault();
        mouseAction(prefs.MiddleClick);
    }
});
surface.addEventListener("mouseup", event => {
    if (event.button === 0 && prefs.CopyOnSelect) mouseAction(1);
});

let queuedFit = 0;
let forceFit = false;
let lastWidth = 0, lastHeight = 0, lastScale = 0;
let reportedSize;
function scheduleFit(force = false) {
    forceFit ||= force;
    if (!queuedFit) queuedFit = requestAnimationFrame(fitTerminal);
}

function fitTerminal() {
    queuedFit = 0;
    const width = surface.clientWidth, height = surface.clientHeight, scale = window.devicePixelRatio;
    if (width < 30 || height < 30) return;
    if (!forceFit && width === lastWidth && height === lastHeight && scale === lastScale) return;
    forceFit = false;
    lastWidth = width;
    lastHeight = height;
    lastScale = scale;
    fit.fit();
    const { cols, rows } = terminal;
    if (reportedSize && cols === reportedSize.cols && rows === reportedSize.rows &&
        width === reportedSize.width && height === reportedSize.height) return;
    reportedSize = { cols, rows, width, height };
    chrome.webview.postMessage({ type: "resize", ...reportedSize });
}

new ResizeObserver(() => scheduleFit()).observe(surface);
window.addEventListener("resize", () => scheduleFit());
document.addEventListener("visibilitychange", () => { if (!document.hidden) scheduleFit(); });

function decodeOutput(encoded) {
    if (Uint8Array.fromBase64) return Uint8Array.fromBase64(encoded);
    const raw = atob(encoded);
    const data = new Uint8Array(raw.length);
    for (let i = 0; i < raw.length; i++) data[i] = raw.charCodeAt(i);
    return data;
}

// xterm invokes write callbacks in parser order. A single cumulative reply covers
// every chunk parsed in this turn, without relying on animation frames in hidden tabs.
let outputFlushQueued = false;
let parsedSequence = 0;
function outputParsed(sequence) {
    if (sequence) parsedSequence = sequence;
    if (outputFlushQueued) return;
    outputFlushQueued = true;
    queueMicrotask(() => {
        outputFlushQueued = false;
        if (parsedSequence) {
            chrome.webview.postMessage({ type: "outputAck", sequence: parsedSequence });
            parsedSequence = 0;
        }
        if (echoMark && !echoMark.snapshot) {
            const b = terminal.buffer.active;
            const last = b.getLine(b.baseY+b.cursorY)?.translateToString(true) ?? "";
            if (last && (last === echoMark.prefix.trimEnd() || /[#$]$/.test(last))) readEcho(echoMark.id);
        }
        refreshControlHint();
        schedulePromptCheck();
    });
}

// All queries run against this local xterm buffer. No shell commands or remote probes.
let echoMark = null;
function clearEchoMark() {
    echoMark?.marker?.dispose();
    echoMark = null;
}
function beginEcho(id) {
    clearEchoMark();
    const b = terminal.buffer.active;
    if (b.type !== "normal") return;
    const prefix = b.getLine(b.baseY + b.cursorY)?.translateToString(false, 0, b.cursorX) ?? "";
    echoMark = { id, prefix, marker: terminal.registerMarker(0), snapshot: null };
}
function readEcho(id) {
    const mark = echoMark;
    if (!mark || mark.id !== id) return null;
    if (mark.snapshot) return mark.snapshot;
    const b = terminal.buffer.active;
    if (b.type !== "normal" || !mark.marker || mark.marker.isDisposed) return null;
    const first = mark.marker.line;
    let lines = [], size = 0;
    const end = b.baseY + b.cursorY;
    for (let i = first; i <= end; i++) {
        const line = b.getLine(i);
        if (!line) return null;
        const s = line.translateToString(!b.getLine(i + 1)?.isWrapped);
        if ((size += s.length + 1) > 65536 || i - first >= 2000)
            return { Text: lines.join("\n").slice(0,65536), State:"partial" };
        if (i > first && line.isWrapped) lines[lines.length-1] += s;
        else lines.push(s);
    }
    if (!lines.length) return null;
    const tail = lines.at(-1);
    const prompt = lines.length > 1 && ((mark.prefix.trim() && tail === mark.prefix.trimEnd()) ||
        /^(?:\([^()\r\n]{1,80}\)\s*)?[\w.-]+@[^:\s]+:[^\r\n]*[#$]\s*$/.test(tail));
    if (prompt) lines.pop();
    if (lines[0]?.startsWith(mark.prefix)) lines[0] = lines[0].slice(mark.prefix.length);
    // Omit only the PTY's exact single-line echo. Shells with echo off keep their first output line.
    if (mark.input && lines[0] === mark.input) lines.shift();
    const value = { Text: lines.join("\n"), State:prompt ? "prompt" : "live" };
    if (prompt) { mark.snapshot = value; mark.input = null; mark.marker.dispose(); }
    return value;
}
function finishPreviousEcho() {
    const mark = echoMark;
    if (!mark || mark.snapshot) return;
    const snapshot = readEcho(mark.id);
    if (!snapshot) { clearEchoMark(); return; }
    mark.snapshot = snapshot.State === "live" ? { Text:snapshot.Text, State:"partial" } : snapshot;
    mark.input = null;
    mark.marker?.dispose();
}
function findInBuffer(query, wanted = -1, expected = "") {
    const b = terminal.buffer.active, hits = [];
    const key = query.toLowerCase();
    if (!key || key.length > 256) return hits;
    for (let y = wanted < 0 ? b.length-1 : wanted; y >= 0 && hits.length < 25; y--) {
        let line = b.getLine(y);
        if (!line) break;
        const endRow = y;
        let text = line.translateToString(true);
        while (line.isWrapped && y > 0 && text.length < 8192) {
            line = b.getLine(--y);
            text = line.translateToString(false) + text;
        }
        const pos = text.toLowerCase().indexOf(key);
        if (pos >= 0) {
            const sample = text.slice(Math.max(0,pos-56),pos+key.length+90);
            if (wanted < 0) hits.push({ Row:y, End:endRow, Text:sample });
            else {
                if (sample !== expected) return false;
                let used = 0, start = 0, cell = 0;
                for (let r=y; r < b.length && used < pos+query.length; r++) {
                    const l = b.getLine(r);
                    for (let x=0; x < l.length && used < pos+query.length;) {
                        const c=l.getCell(x), width=Math.max(1,c.getWidth());
                        if (used <= pos) start = cell;
                        used += (c.getChars() || " ").length;
                        x += width;
                        cell += width;
                    }
                }
                const row = y + Math.floor(start/terminal.cols);
                terminal.scrollToLine(Math.max(0,row-Math.floor(terminal.rows/2)));
                terminal.select(start%terminal.cols,row,cell-start);
                return true;
            }
        }
        if (wanted >= 0) return false;
    }
    return wanted >= 0 ? false : hits;
}

chrome.webview.addEventListener("message", event => {
    const message = event.data;
    switch (message.type) {
        case "connection":
            clearControlStatus();
            canReconnect = message.canReconnect === true;
            break;
        case "language":
        case "appearance":
            if (message.strings) {
                strings = message.strings;
                document.documentElement.lang = strings.lang;
                document.title = "ApexShell · " + strings.terminal;
                document.getElementById("terminal").setAttribute("aria-label", strings.terminal);
                if (!controlStatus.hidden && interruptSent !== null) {
                    controlStatus.textContent = interruptSent ? strings.interrupt : strings.eof;
                    refreshControlHint();
                }
            }
            if (message.type === "appearance") applyAppearance(message);
            break;
        case "echoFinish":
            terminal.write("", finishPreviousEcho);
            break;
        case "echoMark":
            terminal.write("", () => {
                beginEcho(message.id);
                if (echoMark) echoMark.input = message.input;
            });
            break;
        case "output": {
            const sequence = message.sequence;
            terminal.write(decodeOutput(message.data), () => outputParsed(sequence));
            break;
        }
        case "line":
            terminal.writeln(message.data);
            break;
        case "copy":
            chrome.webview.postMessage({ type: "copy", data: terminal.getSelection() });
            break;
        case "focus":
            if (document.hasFocus()) terminal.focus();
            break;
        case "sendStatus":
            clearControlStatus();
            interruptSent = null;
            controlStatus.textContent = message.message;
            controlStatus.hidden = false;
            clearControlTimer = setTimeout(clearControlStatus, 3500);
            break;
        case "controlWritten":
            clearControlStatus();
            interruptSent = message.interrupt;
            controlStatus.textContent = interruptSent ? strings.interrupt : strings.eof;
            controlStatus.hidden = false;
            refreshControlHint();
            clearControlTimer = setTimeout(clearControlStatus, controlStatus.textContent.includes("Ctrl+U") ? 5000 : 1600);
            resetChord();
            terminal.clearSelection();
            terminal.scrollToBottom();
            break;
        case "selectAll": terminal.selectAll(); break;
        case "clearView": terminal.clear(); break;
        case "bottom":
            terminal.scrollToBottom();
            terminal.focus();
            break;
        case "find": {
            const needle = String(message.data).toLocaleLowerCase();
            if (!needle) break;
            const buffer = terminal.buffer.active;
            const first = terminal.getSelectionPosition()?.start.y ?? buffer.length;
            for (let n = 1; n <= buffer.length; n++) {
                const y = (first - n + buffer.length) % buffer.length;
                const line = buffer.getLine(y);
                if (!line) continue;
                const index = line.translateToString(true).toLocaleLowerCase().indexOf(needle);
                if (index < 0) continue;
                let col = 0, consumed = 0, start = 0;
                while (col < line.length && consumed < index + needle.length) {
                    const cell = line.getCell(col);
                    if (consumed <= index) start = col;
                    consumed += (cell.getChars() || " ").length;
                    col += Math.max(1, cell.getWidth());
                }
                terminal.scrollToLine(Math.max(0, y - Math.floor(terminal.rows/2)));
                terminal.select(start, y, col - start);
                break;
            }
            break;
        }
        case "notice":
            terminal.writeln("\r\n" + String(message.data).replace(/[\u0000-\u001f\u007f-\u009f]/g, " "));
            break;
        case "reset":
            clearTimeout(promptTimer);
            // Queue the reset behind any outstanding writes from the previous session.
            terminal.write("", () => {
                clearTimeout(promptTimer);
                explicitPath = false;
                clearEchoMark();
                terminal.reset();
            });
            break;
        case "fit":
            scheduleFit();
            break;
        case "paste":
            terminal.paste(message.data);
            break;
    }
});

// Measure the bundled face before xterm computes the first terminal grid.
document.fonts.load('14px "DejaVu Sans Mono"').catch(() => {}).finally(() => {
    chrome.webview.postMessage({ type: "ready" });
    scheduleFit(true);
});
