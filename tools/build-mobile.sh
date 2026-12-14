#!/usr/bin/env bash
# 前提：.NET 10 SDK + MAUI workload（iOS 还需 Xcode）；仓库根已 npm ci。用法：bash tools/build-mobile.sh [android|ios|all]
set -euo pipefail
cd "$(dirname "$0")/.."
target="${1:-all}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

echo "== 0) 资产前置"
[ -d node_modules/@xterm ] || npm ci --ignore-scripts --no-audit --no-fund

echo "== 1) 纯托管层"
dotnet restore src/MobileSecurity/ApexShell.Mobile.Security.csproj --configfile NuGet.Config
dotnet build   src/MobileSecurity/ApexShell.Mobile.Security.csproj -c Release --no-restore

echo "== 2) 无框架测试（9 个工程）"
fail=0
for p in tests/MobileSecurity tests/MobileWorkspace tests/MobileTerminal \
         tests/MobileInteraction tests/MobileSync tests/MobileFiles \
         tests/MobileFilesSync tests/MobileMonitor tests/MobileResilience; do
  if ls "$p"/*.csproj >/dev/null 2>&1; then
    echo "-- $p"
    dotnet restore "$p" --configfile NuGet.Config >/dev/null
    dotnet run --project "$p" -c Release || fail=1
  else
    echo "-- $p 尚未落地（跳过）"
  fi
done

if [ "$target" = "android" ] || [ "$target" = "all" ]; then
  echo "== 3) Android"
  dotnet restore src/Mobile/ApexShell.Mobile.csproj --configfile NuGet.Config
  dotnet build   src/Mobile/ApexShell.Mobile.csproj -f net10.0-android -c Release --no-restore
fi

if [ "$target" = "ios" ] || [ "$target" = "all" ]; then
  echo "== 4) iOS（需 macOS + Xcode）"
  if [ "$(uname -s)" = "Darwin" ]; then
    dotnet build src/Mobile/ApexShell.Mobile.csproj -f net10.0-ios -c Release --no-restore \
      -p:RuntimeIdentifier=iossimulator-arm64
  else
    echo "跳过 iOS（非 macOS）"
  fi
fi

if [ "$fail" -ne 0 ]; then echo "❌ 有测试失败"; exit 1; fi
echo "✅ 构建与测试完成"
