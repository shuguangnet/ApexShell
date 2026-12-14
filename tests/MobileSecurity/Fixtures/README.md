# SSH 私钥测试样本

`encrypted-ed25519.openssh` 是一把**一次性生成、口令已知、仅供测试**的 OpenSSH 加密私钥。

- 口令：`t3-fixture-passphrase`
- 类型：Ed25519
- 用途：验证 `MobileKeyInspector.RequiresPassphrase` 与 `SshKeyLibrary.Import` 的口令保护路径
  （`SshKeyChecks.EncryptedFixtureRequiresPassphraseAsync`、`InspectorMatchesPathVariantAsync`）

**重新生成（若样本损坏或需要换口令）**

