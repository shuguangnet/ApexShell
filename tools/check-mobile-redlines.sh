#!/usr/bin/env bash
# ApexShell 移动端红线门禁。用法：bash tools/check-mobile-redlines.sh
set -uo pipefail
cd "$(dirname "$0")/.." || exit 2
fail=0
red(){ printf '\033[31mRED\033[0m %s\n' "$*"; fail=1; }
ok(){  printf '\033[32mOK \033[0m %s\n' "$*"; }
empty(){ local name="$1"; shift; local out; out="$("$@" 2>/dev/null)"; \
  if [ -n "$out" ]; then red "$name"; printf '%s\n' "$out" | head -20; else ok "$name"; fi; }
nonempty(){ local name="$1"; shift; local out; out="$("$@" 2>/dev/null)"; \
  if [ -z "$out" ]; then red "$name"; else ok "$name"; fi; }

# ── G1 桌面零破坏：相对于 main（或工作区）只允许 2 个既有文件被改 ──────────
if git rev-parse --verify main >/dev/null 2>&1 && [ "$(git rev-parse HEAD)" != "$(git rev-parse main)" ]; then
  changed=$(git diff --name-only main HEAD -- src/Core src/App | sort)
  diff_core_cmd="git diff main HEAD -- src/Core"
  diff_app_static_cmd="git diff --name-only main HEAD -- src/App/Terminal/index.html src/App/Terminal/terminal.css"
else
  changed=$(git status --porcelain src/Core src/App | awk '{print $NF}' | sort)
  diff_core_cmd="git diff HEAD -- src/Core"
  diff_app_static_cmd="git diff --name-only HEAD -- src/App/Terminal/index.html src/App/Terminal/terminal.css"
fi
allowed=$(printf '%s\n' src/App/Terminal/terminal.js src/Core/SshWorkbench.Core.csproj | sort)
if [ "$changed" = "$allowed" ]; then ok "G1 桌面改动面 = 2 个文件"; \
else red "G1 桌面改动面异常"; printf '%s\n' "$changed"; fi
empty "G1b Core 未新增 InternalsVisibleTo 之外的改动" \
  bash -c "$diff_core_cmd | grep -E '^\+' | grep -v 'InternalsVisibleTo Include=\"ApexShell.Mobile\"' | grep -v '^+++'"
empty "G1c 桌面 index.html / css 未改" bash -c "$diff_app_static_cmd"

# ── G2 无额外 NuGet ───────────────────────────────────────────────────────
empty "G2 移动端无第三方包（除 Maui.Controls）" \
  bash -c "grep -rn '<PackageReference' src/Mobile src/MobileSecurity tests/Mobile* 2>/dev/null \
           | grep -v 'Microsoft.Maui.Controls' | grep -v 'SSH.NET'"

# ── G3 明文密码/私钥零落盘 ────────────────────────────────────────────────
empty "G3a 没有把 secret/password 直接写盘" \
  bash -c "grep -rniE '(WriteAllText|AppendAllText|JsonFile\.Write|SecureStorage\.Set|Preferences\.Set).*(secret|password|passphrase)' \
           src/Mobile src/MobileSecurity 2>/dev/null"
empty "G3b 私钥导入不接触暂存" grep -rn "IFileStaging" src/MobileSecurity/Keys 2>/dev/null
nonempty "G3c 私钥字节被清零" grep -rn "CryptographicOperations.ZeroMemory" src/MobileSecurity/Keys 2>/dev/null
empty "G3d 移动端不直接调用 PortableVault 写入口（白名单：MobileVaultGuard/VaultKeyState/UnprotectedWorkspaceMigration）" \
  bash -c "grep -rnE 'PortableVault\.(Create|Open|ChangePassword)\(' src/MobileSecurity src/Mobile 2>/dev/null \
           | grep -vE 'MobileVaultGuard\.cs|VaultKeyState\.cs|UnprotectedWorkspaceMigration\.cs' | grep -vE '///|//'"
empty "G3e 不允许非迁移场景使用 null 口令" \
  bash -c "grep -rnE '(ChangePassword|Open)\([^)]*null' src/MobileSecurity src/Mobile 2>/dev/null | grep -v '//' | grep -v 'UnprotectedWorkspaceMigration.cs'"
empty "G3f APXOPEN1 仅出现在金库检测/服务/迁移白名单" \
  bash -c "grep -rln 'APXOPEN1' src/MobileSecurity src/Mobile 2>/dev/null \
           | grep -vE 'VaultHeaderInspector\.cs|MobileVaultGuard\.cs|UnprotectedWorkspaceMigration\.cs|VaultService\.cs|VaultKeyState\.cs|VaultCredential\.cs|WorkspaceGateService\.cs|WorkspaceRestoreService\.cs|RestoreWorkspaceViewModel\.cs'"

# ── G4 切后台清内存 ──────────────────────────────────────────────────────
nonempty "G4 存在 ClearInMemorySecrets / ClearManualSecrets" \
  bash -c "grep -rn 'ClearInMemorySecrets\|ClearManualSecrets' src/Mobile src/MobileSecurity 2>/dev/null"

# ── G5 指纹变化绝不自动重连 ──────────────────────────────────────────────
nonempty "G5a 分类器识别 HostPinException" grep -rn "HostPinException" src/MobileSecurity/Resilience 2>/dev/null
nonempty "G5b HostKeyMismatch 在不可重试集合" \
  bash -c "grep -n 'HostKeyMismatch' src/MobileSecurity/Resilience/ReconnectPolicy.cs src/MobileSecurity/Resilience/ResilienceContracts.cs 2>/dev/null"
empty "G5c 没有任何地方 catch HostPinException 后继续重试" \
  bash -c "grep -rn -A3 'catch.*HostPinException' src/MobileSecurity/Resilience src/Mobile 2>/dev/null | grep -i 'retry\|Signal('"

# ── G6 零埋点 / 零上报 / 零联网 ──────────────────────────────────────────
empty "G6a 无埋点 SDK" \
  bash -c "grep -rniE 'appcenter|sentry|firebase|crashlytics|mixpanel|umeng|bugly|analytics|telemetry' \
           src/Mobile src/MobileSecurity 2>/dev/null"
empty "G6b 无 BCL 网络栈" \
  bash -c "grep -rnE 'new HttpClient|WebRequest|new Socket|Dns\.' src/Mobile src/MobileSecurity 2>/dev/null"
empty "G6c 云端同步恒关闭" \
  bash -c "grep -rn 'Enabled' src/MobileSecurity/Sync/IWorkspaceSyncProvider.cs 2>/dev/null | grep -v 'false'"

# ── G7 沙盒与权限最小化 ──────────────────────────────────────────────────
python3 - <<'PY'
import sys, re, pathlib
fail = False
strip_xml_comments = lambda s: re.sub(r'<!--.*?-->', '', s, flags=re.S)

man = pathlib.Path('src/Mobile/Platforms/Android/AndroidManifest.xml')
allowed = {
 'android.permission.INTERNET',
 'android.permission.ACCESS_NETWORK_STATE',
 'android.permission.FOREGROUND_SERVICE',
 'android.permission.FOREGROUND_SERVICE_DATA_SYNC',
 'android.permission.POST_NOTIFICATIONS',
}
if man.exists():
    txt = strip_xml_comments(man.read_text(encoding='utf-8'))
    perms = set(re.findall(r'android:name="(android\.permission\.[^"]+)"', txt))
    extra = perms - allowed
    if extra:
        print('RED G7a manifest 出现未批准权限:', sorted(extra)); fail = True
    for bad in ('MANAGE_EXTERNAL_STORAGE', 'READ_EXTERNAL_STORAGE', 'WRITE_EXTERNAL_STORAGE',
                'QUERY_ALL_PACKAGES', 'usesCleartextTraffic="true"', 'allowBackup="true"'):
        if bad in txt:
            print('RED G7b manifest 含禁止项:', bad); fail = True
    if not fail: print('OK  G7 manifest 权限最小化')
else:
    print('RED G7 manifest 缺失'); fail = True

plist = pathlib.Path('src/Mobile/Platforms/iOS/Info.plist')
banned = ('NSAllowsArbitraryLoads', 'UIBackgroundModes', 'NSCameraUsageDescription',
          'NSPhotoLibraryUsageDescription', 'UIApplicationSceneManifest')
if plist.exists():
    txt = strip_xml_comments(plist.read_text(encoding='utf-8'))
    hit = [b for b in banned if b in txt]
    if hit:
        print('RED G7c Info.plist 含禁止键:', hit); fail = True
    else:
        print('OK  G7 Info.plist 无禁止键')
else:
    print('RED G7 Info.plist 缺失'); fail = True

ios = list(pathlib.Path('src/Mobile').rglob('*.cs')) if pathlib.Path('src/Mobile').exists() else []
start = stop = 0
for f in ios:
    for line in f.read_text(encoding='utf-8', errors='ignore').splitlines():
        s = line.strip()
        if s.startswith('//'): continue
        start += line.count('StartAccessingSecurityScopedResource(')
        stop  += line.count('StopAccessingSecurityScopedResource(')
if start or stop:
    if start < 1 or stop < 1:
        print(f'RED G7d Start/Stop 缺失成对调用: {start}/{stop}'); fail = True
    else:
        print(f'OK  G7d security-scoped 成对覆盖 ({start} start / {stop} catch+finally stop)')

staging = [f for f in ios if 'Staging' in f.name]
if staging:
    bad = [str(f) for f in staging if ('CacheDirectory' not in f.read_text(encoding='utf-8', errors='ignore')
                                       and 'MauiKeyPaths.StagingDirectory' not in f.read_text(encoding='utf-8', errors='ignore'))]
    if bad:
        print('RED G7e 暂存目录未使用 CacheDirectory/StagingDirectory:', bad); fail = True
    else:
        print('OK  G7e 暂存目录使用 CacheDirectory / MauiKeyPaths.StagingDirectory')

sys.exit(1 if fail else 0)
PY
[ $? -ne 0 ] && fail=1

# ── G8 移动端不依赖桌面 csproj / 桌面不知道移动 ──────────────────────────────
empty "G8a 移动端工程不引用桌面 csproj" grep -rn "SshWorkbench.csproj" src/Mobile src/MobileSecurity 2>/dev/null
empty "G8b 桌面/既有测试不引用 Mobile" \
  bash -c "grep -rn 'ApexShell.Mobile' src/App src/Core tests/Smoke tests/UiCheck 2>/dev/null | grep -v 'InternalsVisibleTo'"

# ── G9 Resilience 层零 UI 依赖 ────────────────────────────────────────────
empty "G9 Resilience 不依赖 MAUI/平台/其它业务层" \
  bash -c "grep -rn -v '^\s*///\|^\s*//' src/MobileSecurity/Resilience | grep -E 'using (Microsoft\.Maui|Android\.|UIKit\.|Foundation\.)|ApexShell\.Mobile\.(Platform|Features)|TerminalSessionController|SftpTerminalFilesHost|MonitorHost' 2>/dev/null || true"

echo
if [ "$fail" -ne 0 ]; then echo "❌ 红线门禁未通过"; exit 1; fi
echo "✅ 全部红线门禁通过"
