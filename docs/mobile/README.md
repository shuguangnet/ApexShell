# ApexShell 移动端（Android / iOS）

本目录只描述**移动端**。桌面端的构建与发布见 `docs/build.md`，用户手册见 `docs/guide.md`。
移动端与桌面**共用同一份核心层与同一份终端前端资产**，桌面构建与发布链路不受任何影响。

---

## 1. 架构全景

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│ src/Mobile  (MAUI, net10.0-android;net10.0-ios)                              │
│   Pages/          TerminalPage / TerminalKeyToolbar / TerminalTabBar         │
│   Platform/       TerminalTabHost、HybridWebViewTerminalView、生命周期网关    │
│   Platform/Security   MauiKeyPaths / SecureStorageKeyProtector / 选择器       │
│   Platform/Lifecycle  AppLifecycleGateway / 前后台 / 网络 / 内存 / 前台服务    │
│   Features/       Connections / Workspace / Files / Monitor（VM + XAML）      │
│   Resources/Raw/wwwroot   index.html（移动专用）+ HybridWebView.js            │
└───────────────┬──────────────────────────────┬───────────────────────────────┘
                │ ProjectReference             │ MauiAsset（只读引用，不复制回源）
┌───────────────▼──────────────────────┐      ┌▼──────────────────────────────┐
│ src/MobileSecurity (net10.0, 零 MAUI)│      │ src/App/Terminal/terminal.js   │
│  Terminal/  会话引擎/历史/背压/ANSI   │      │ src/App/Terminal/terminal.css  │
│  Interaction/ 触控/快捷键/剪贴板策略  │      │ src/App/Terminal/DejaVu*.ttf   │
│  Files/      SFTP 会话/队列/清扫      │      │ node_modules/@xterm/**         │
│  Monitor/    CPU/内存/进程采样        │      └───────────────────────────────┘
│  Sync/       终端 ↔ SFTP 目录联动     │
│  Resilience/ 重连/生命周期/内存压力    │
│  Vault|Security|Credentials|Keys     │
└───────────────┬──────────────────────┘
                │ ProjectReference（唯一）
┌───────────────▼──────────────────────────────────────────────────────────────┐
│ src/Core (net10.0)  —— 与桌面完全同一份，零改动（除 csproj +1 行 InternalsVisibleTo）│
│  SshTransport / TerminalSession / RemoteFiles / LinuxMonitor / PortableVault …  │
│  SSH.NET 2026.0.1 → BouncyCastle 2.7.0                                        │
└──────────────────────────────────────────────────────────────────────────────┘
```

**依赖方向（单向，无环）**：`Mobile → MobileSecurity → Core`；`Mobile → Core`；
桌面 `App → Core`；`tests/Smoke → Core`；`tests/UiCheck → App → Core`。
**桌面永远不知道移动端存在**（`App`、`Core`、既有 `tests` 均不引用 `ApexShell.Mobile`）。

---

## 2. 复用边界（哪些是"同一份代码"）

| 能力 | 复用方式 | 说明 |
| --- | --- | --- |
| SSH 连接 / 主机指纹 / 跳板机 / 代理 | `src/Core` 原样 `ProjectReference` | `SshTransport`、`HostPins`、`SshRoute`，零改动 |
| 凭据与私钥的加密落盘 | Core 的 `PortableVault` / `PortableCredentials` / `SshKeyLibrary` | 移动端只经 `MobileVaultGuard` 调用（禁止散落调用） |
| 连接配置 / 分组 / 回收站 / 备份 | Core 的 `Workspace` / `WorkspaceStore` / `WorkspaceBackup` | 移动端 `ConnectionDraft` 保证无损 |
| SFTP | Core 的 `RemoteFiles` + `MobileSecurity/Files` 的队列/导航 | 每标签两条通道（控制 + 传输） |
| 监控采样 | Core 的 `LinuxMonitor` / `TerminalSession.ReadSystemAsync` | 同一条 SSH 连接（anchor） |
| 终端渲染 | **桌面同一份** `terminal.js` / `terminal.css` / 字体 / xterm.js | 移动 `index.html` 多加载官方桥 `HybridWebView.js` |
| 译文词表 | 桌面 `src/App/Locales/*.json`（只读 EmbeddedResource） | 键为中文原文；移动新增词条在 `Resources/Locales.Mobile/` |

**不复用（明确不迁移）**：WPF 视觉体系、`AvalonEdit`、`Microsoft.Web.WebView2`、`vendor/Xray`（VLESS 桌面专属）、RDP、ZMODEM（rz/sz）。

---

## 3. 桌面兼容原则（改动边界只有 2 处）

1. **`src/Core/SshWorkbench.Core.csproj` 只多 1 行** `<InternalsVisibleTo Include="ApexShell.Mobile" />`。
   它不改变 TFM、不改变包图、不改变 `packages.lock.json`（NuGet 还原与程序集可见性无关）。
2. **`src/App/Terminal/terminal.js` 顶部 +8/-0 行 shim**，把 WebView2 的 `chrome.webview` 适配到 MAUI `HybridWebView`。桌面页面从不加载 `HybridWebView.js`，因此 `window.HybridWebView === undefined`，`if (hybrid)` 恒假，桌面 `chrome.webview` 对象保持原样。
3. **不新增仓库根级构建文件**：`ApexShell.sln`、`Directory.Build.props`、`Directory.Packages.props`、`global.json` 一律不加。移动构建一律用显式工程路径。
4. **不改** `build.ps1`、`WindowsPortable.props`、`NuGet.Config`、`package*.json`、`.gitignore`、`docs/build.md`。

---

## 4. 已知限制（如实清单）

| # | 限制 | 原因 |
| --- | --- | --- |
| L1 | 不支持 RDP 与 VLESS 连接（编辑器中显式禁用并给出文案） | 桌面专属依赖 WPF/WebView2/Xray |
| L2 | 不支持 ZMODEM（rz/sz） | Core 的 public `ReadAsync` 不暴露 `ZDialogs` |
| L3 | 自动重连 = 重新开一个 shell（远端进程不保留） | SSH 语义；要保留需远端 tmux/screen |
| L4 | 自动重连成功后 SFTP 文件面板回到 `~`（不是上次目录） | 每连接建一次 SFTP 会话，重连后重置 |
| L5 | iOS 进后台不保活：传输中止、终端断开，回前台重连并回放历史 | iOS 沙盒策略约束；Android 使用前台数据同步服务 |
| L6 | 最多同时保活 2 个 WebView（低端机可降为 1） | 移动内存预算 |
| L7 | 私有暂存受单文件上限与可用空间预检约束；系统可清理 Cache | 冷启动 `SftpStagingJanitor` 清理残留 |
| L8 | 文本编辑单文件上限 4 MiB（超出只读预览/拒绝） | `SftpTextDocumentService` |
| L9 | 监控依赖服务器的 Exec 通道；被禁用时显示"不可用"而非报错 | `LinuxMonitor`/`EnableExecChannel` |
| L10 | 云端同步不可用（只有关闭实现） | `SyncPolicy.Enabled = false` |
| L11 | 无任何埋点 / 崩溃上报 / 联网遥测 | 安全红线 |
| L12 | 设备密钥丢失后不会静默重建，必须输入主密码或恢复备份 | 防止数据静默丢失 |
| L13 | 解锁期间 vault 的 data key 常驻内存；切后台清临时手动密码 | 移动可用性与安全权衡 |
| L14 | 指纹变化只提示、不提供"忽略" | 安全红线 |

---

## 5. 构建与外部前置依赖

> 注意：在无 .NET 10 SDK / MAUI workload 的机器上无法执行编译；另外 `src/Mobile/Resources/Raw/wwwroot/scripts/HybridWebView.js`（.NET MAUI 10 官方 JS 桥）与 `packages.lock.json` 需在具备网络与 .NET 10 SDK 的环境按以下前置步骤获取/生成后再提交锁文件。

### 5.1 前置准备

1. `npm ci --ignore-scripts --no-audit --no-fund`（填充 `node_modules/@xterm/**`）
2. 安装 .NET 10 SDK 与 `dotnet workload install maui`（Android 需 JDK 17 + Android SDK；iOS 需 macOS + Xcode）
3. 从 .NET MAUI 官方 `HybridWebView` 文档或官方模板获取 `HybridWebView.js` 放入 `src/Mobile/Resources/Raw/wwwroot/scripts/HybridWebView.js`（切勿手写篡改，末尾必须含 `window.HybridWebView.Init();`）
4. 首次还原生成各自工程的 `packages.lock.json`：

```bash
dotnet restore src/MobileSecurity/ApexShell.Mobile.Security.csproj --configfile NuGet.Config
dotnet restore src/Mobile/ApexShell.Mobile.csproj --configfile NuGet.Config
for p in tests/MobileSecurity tests/MobileWorkspace tests/MobileTerminal \
         tests/MobileInteraction tests/MobileSync tests/MobileFiles \
         tests/MobileFilesSync tests/MobileMonitor tests/MobileResilience; do
  dotnet restore "$p" --configfile NuGet.Config
done
```

### 5.2 一键构建与测试

```bash
# 运行安全与红线静态门禁
bash tools/check-mobile-redlines.sh

# 在具备 .NET 10 SDK (+ MAUI workload) 的机器运行全部纯托管单元测试与构建
bash tools/build-mobile.sh [android|ios|all]
```

---

## 6. 9 个纯托管测试工程

| 工程 | 覆盖 |
| --- | --- |
| `tests/MobileSecurity` | 设备密钥/解锁/导出/暂存/路径/私钥口令 |
| `tests/MobileWorkspace` | 连接/分组 CRUD、无损红线、回收站、`.apexbak` 恢复 |
| `tests/MobileTerminal` | 背压/UTF-8/历史/ANSI/防抖/恢复/会话/路由/池/键序 |
| `tests/MobileInteraction` | 粘滞键/快捷键/字号/软键盘/标签/池/UI 命令 |
| `tests/MobileSync` | 目录追踪/门控/转义/双向协同 |
| `tests/MobileFiles` | 导航/传输队列/文本/操作/清扫 |
| `tests/MobileFilesSync` | 与 T7 协同器的闭环 |
| `tests/MobileMonitor` | 指标/环形/策略/进程/解析/引擎 |
| `tests/MobileResilience` | 退避/分类/协调器/隔离/内存/生命周期 |

桌面回归（Windows）：`pwsh ./build.ps1` + `tests/UiCheck` + `tests/Smoke/loopback.py`。

---

## 7. 安全红线（改代码前必读）

- 明文密码/私钥**零落盘**；私钥只经 `.apexbak` 导出。
- 指纹变化（`HostPinException`）**绝不自动重连、绝不跳过**。
- 云端同步默认关闭；无任何第三方埋点/上报/联网遥测。
- 移动端不直接调用 `PortableVault.Create/Open/ChangePassword`（只允许 `MobileVaultGuard`）。
- 一次门禁跑完全部红线：`bash tools/check-mobile-redlines.sh`。

---

## 8. 回滚

分三层：① 只撤 MAUI UI、保留纯托管层；② 全部撤回、恢复桌面基线；③ 按任务逆序撤回。
完整命令与验证标准见 [ROLLBACK.md](./ROLLBACK.md)。
