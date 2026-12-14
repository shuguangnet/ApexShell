# ApexShell 移动端回滚方案

> 所有移动端产物均位于新增目录（`src/Mobile*`、`tests/Mobile*`、`docs/mobile`、`tools/*mobile*`），对既有桌面端仅改动 `src/Core/SshWorkbench.Core.csproj`（+1 行 `InternalsVisibleTo`）与 `src/App/Terminal/terminal.js`（+8/-0 行 shim）。
> 执行以下操作前请先跑 dry-run（`git clean -nd`），确认无误后再删除。

## 场景 S1：只回滚移动端 UI，保留纯托管安全层与测试

适用于 MAUI 壳层出现问题，需保留 `src/MobileSecurity` 与 9 个 `net10.0` 测试工程。

```bash
# 1) 空跑确认待删除范围
git clean -nd src/Mobile tools/build-mobile.sh

# 2) 删除 MAUI 宿主与页面
git clean -fdx src/Mobile tools/build-mobile.sh

# 3) 还原桌面资产与 Core 的唯一改动
git checkout -- src/App/Terminal/terminal.js src/Core/SshWorkbench.Core.csproj

# 4) 验证
git status --porcelain src/App src/Core
dotnet build src/MobileSecurity/ApexShell.Mobile.Security.csproj -c Release
dotnet run --project tests/MobileSecurity -c Release
dotnet run --project tests/MobileWorkspace -c Release
```

## 场景 S2：完全回退全部移动端改动，恢复桌面基线 `6e68f85`

```bash
# 1) 精确还原 2 个既有文件
git checkout -- src/Core/SshWorkbench.Core.csproj src/App/Terminal/terminal.js

# 2) 空跑确认新增目录
git clean -nd src/Mobile src/MobileSecurity \
             tests/MobileSecurity tests/MobileWorkspace tests/MobileTerminal \
             tests/MobileInteraction tests/MobileSync tests/MobileFiles \
             tests/MobileFilesSync tests/MobileMonitor tests/MobileResilience \
             docs/mobile tools/check-mobile-redlines.sh tools/build-mobile.sh

# 3) 删除全部移动端新增
git clean -fdx src/Mobile src/MobileSecurity \
                tests/MobileSecurity tests/MobileWorkspace tests/MobileTerminal \
                tests/MobileInteraction tests/MobileSync tests/MobileFiles \
                tests/MobileFilesSync tests/MobileMonitor tests/MobileResilience \
                docs/mobile tools/check-mobile-redlines.sh tools/build-mobile.sh

# 4) 若已提交回仓库，使用可审计 revert：
# git revert -m 1 <merge-sha>
```

## 场景 S3：按任务逆序回滚

- **T10（韧性层）** 为叶子节点，可单独撤回（撤回前需同步恢复 `AndroidTransferKeepAlive.cs` 并撤销 `MauiProgram` / `Host` 对 T10 的引用）。
- **T9 → T8 → T7 → T6** 需按逆序逐个回滚（下游依赖上游导出符号）。
- **T2–T5** 涉及全局骨架与公共契约，回滚等同于场景 **S2**。

## 回滚完成定义

1. `git status --porcelain src/App src/Core` 为空（S2 全仓为空）。
2. Windows 上 `pwsh ./build.ps1`、`tests/UiCheck`、`tests/Smoke` 均与基线 `6e68f85` 一致。
3. `grep -rn "ApexShell.Mobile" src/App src/Core tests/Smoke tests/UiCheck` 在 S2 下为空。
