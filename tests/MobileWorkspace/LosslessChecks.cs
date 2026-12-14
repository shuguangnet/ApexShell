// tests/MobileWorkspace/LosslessChecks.cs（新增）
using System.Reflection;
using System.Text.Json.Nodes;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

internal static class LosslessChecks
{
    private const string HeaderPassword = "header-master-pw";
    private const string BackupPassword = "backup-password";

    internal static void Run()
    {
        ApplyKeepsEveryUnmodifiedField();
        ApplyKeepsDesktopOnlyRoute();
        ApplyRejectsNewVless();
        ApplyKeepsKeyPathRules();
        ApplyKeepsRequiresProxy();
        WorkspaceRoundTripPreservesVlessNodes();
        UnknownFieldAuditAndMerge();
        PreservingWriterRoundTripsWithCore();
        CapabilitiesMarkDesktopOnly();
        CredentialIdentityMatchesCore();
        Harness.Pass("LosslessChecks");
    }

    /// <summary>每个字段都给非默认值：只要 Apply 漏掉一个，这条就会失败。</summary>
    private static ServerProfile FullyPopulatedProfile(Guid? groupId = null)
    {
        var group = groupId ?? Guid.NewGuid();
        return new ServerProfile(
            Guid.NewGuid(), "桌面机", "192.0.2.9", 3389, "CORP\\demo", group,
            AuthenticationKind.PrivateKey, @"C:\keys\id_ed25519", "gb18030",
            ImportId: "client/RemoteDesktop/ABCDEF", ImportNote: "需设置网络",
            RequiresProxy: false, Protocol: ProtocolKind.Rdp,
            Route: new RouteSettings(RouteKind.Vless, "203.0.113.10", 443, ProtectedNode: "dmxlc3M6Ly9leGFtcGxl"),
            Forwards: [new PortMapping(false, 8080, "127.0.0.1", 80)],
            ManagedKeyId: Guid.NewGuid(), Notes: "机房 A",
            EnableExecChannel: false, RdpDisplay: new RdpDisplaySettings(2560, 1440, true));
    }

    private static void ApplyKeepsEveryUnmodifiedField()
    {
        var fixture = FullyPopulatedProfile();
        var draft = new ConnectionDraft
        {
            Name = "改名后的桌面机",          // 唯一修改
            Host = fixture.Host,
            Port = fixture.Port,
            Username = fixture.Username,
            GroupId = fixture.GroupId,
            Authentication = fixture.Authentication,
            ManagedKeyId = fixture.ManagedKeyId,
            Encoding = fixture.Encoding,
            Notes = fixture.Notes,
            EnableExecChannel = fixture.EnableExecChannel,
            // 刻意不写 Route/Forwards：默认 Keep
        };

        var saved = draft.Apply(fixture, fixture.Id);
        var properties = typeof(ServerProfile).GetProperties()
            .Where(property => property.Name != nameof(ServerProfile.Endpoint))   // [JsonIgnore] 计算属性
            .ToArray();
        Harness.Check(properties.Length >= 19, $"ServerProfile 的属性数异常（{properties.Length}）");

        foreach (var property in properties)
        {
            if (property.Name == nameof(ServerProfile.Name)) continue;
            var expected = property.GetValue(fixture);
            var actual = property.GetValue(saved);
            Harness.Check(Equals(expected, actual), $"字段 {property.Name} 在保存时被改写（红线）");
        }
        Harness.Equal("改名后的桌面机", saved.Name, "唯一被修改的字段应生效");
        Harness.Pass("Lossless.ApplyKeepsEveryUnmodifiedField");
    }

    private static void ApplyKeepsDesktopOnlyRoute()
    {
        var fixture = FullyPopulatedProfile();

        // RDP + VLESS：移动端只改名字，Route（含 ProtectedNode）必须逐字段相等
        var saved = new ConnectionDraft { Name = "RDP-改名", Host = fixture.Host, Port = fixture.Port, Username = fixture.Username }
            .Apply(fixture, fixture.Id);
        Harness.Equal(fixture.Route, saved.Route, "VLESS Route 必须原样保留（红线 R2）");
        Harness.Equal("dmxlc3M6Ly9leGFtcGxl", saved.Route!.ProtectedNode, "ProtectedNode 不得丢失");
        Harness.Equal(fixture.RdpDisplay, saved.RdpDisplay, "RdpDisplay 必须原样保留（红线 R1）");
        Harness.Equal(fixture.Forwards, saved.Forwards, "Forwards 必须原样保留");
        Harness.Equal(ProtocolKind.Rdp, saved.Protocol, "Protocol 不得被改成 SSH");

        // 端口映射的显式 Replace 仍然可用
        var withForwards = new ConnectionDraft
        {
            Name = fixture.Name, Host = fixture.Host, Port = fixture.Port, Username = "root",
            ForwardsMode = ForwardsUpdate.Replace,
            Forwards = [new PortMapping(true, 9000, "10.0.0.5", 9000)],
        }.Apply(fixture, fixture.Id);
        Harness.Equal(1, withForwards.Forwards!.Length, "显式替换端口映射应生效");
        Harness.Check(withForwards.Forwards[0].Remote, "远程转发标志应保留");

        Harness.Pass("Lossless.ApplyKeepsDesktopOnlyRoute");
    }

    private static void ApplyRejectsNewVless()
    {
        var ssh = new ServerProfile(Guid.NewGuid(), "s", "192.0.2.1", 22, "root");
        var draft = new ConnectionDraft
        {
            Name = "x", Host = "192.0.2.1", Port = 22, Username = "root",
            RouteMode = RouteUpdate.Replace,
            Route = new RouteSettings(RouteKind.Vless, "203.0.113.1", 443, ProtectedNode: "node"),
        };
        Harness.Throws<ArgumentException>(() => draft.Apply(ssh, ssh.Id), "移动端不得把连接改/新建为 VLESS（红线 R5）");
        Harness.Throws<ArgumentException>(() => draft.Apply(null, Guid.NewGuid()), "新建时同样拒绝 VLESS");

        var rdp = FullyPopulatedProfile();
        var rdpDraft = new ConnectionDraft
        {
            Name = "x", Host = rdp.Host, Port = rdp.Port, Username = rdp.Username,
            RouteMode = RouteUpdate.Replace,
            Route = new RouteSettings(RouteKind.Socks5, "127.0.0.1", 1080),
        };
        Harness.Throws<ArgumentException>(() => rdpDraft.Apply(rdp, rdp.Id), "RDP 只允许 Direct/Vless（Core 规则）");
        Harness.Pass("Lossless.ApplyRejectsNewVless");
    }

    private static void ApplyKeepsKeyPathRules()
    {
        var desktopFileKey = new ServerProfile(Guid.NewGuid(), "k", "192.0.2.1", 22, "root",
            Authentication: AuthenticationKind.PrivateKey, KeyPath: @"C:\keys\id_rsa");

        // 只改名：KeyPath 必须保留（红线 D5）
        var renamed = new ConnectionDraft
        {
            Name = "k2", Host = desktopFileKey.Host, Port = 22, Username = "root",
            Authentication = AuthenticationKind.PrivateKey,
        }.Apply(desktopFileKey, desktopFileKey.Id);
        Harness.Equal(@"C:\keys\id_rsa", renamed.KeyPath, "未变更密钥时 KeyPath 必须保留");

        // 显式选库内密钥：KeyPath 清空、ManagedKeyId 生效（与桌面 SshKeySelection.Managed 同义）
        var managedId = Guid.NewGuid();
        var managed = new ConnectionDraft
        {
            Name = "k2", Host = desktopFileKey.Host, Port = 22, Username = "root",
            Authentication = AuthenticationKind.PrivateKey, ManagedKeyId = managedId,
        }.Apply(desktopFileKey, desktopFileKey.Id);
        Harness.Equal<Guid?>(managedId, managed.ManagedKeyId, "应切到库内密钥");
        Harness.Equal<string?>(null, managed.KeyPath, "库内密钥应清空 KeyPath");

        // 关联密钥时清掉导入提示（桌面 MainWindow.xaml.cs:728 同义）
        var noteProfile = desktopFileKey with { ImportNote = FinalShellImporter.MissingKeyNote };
        var cleaned = new ConnectionDraft
        {
            Name = "k3", Host = noteProfile.Host, Port = 22, Username = "root",
            Authentication = AuthenticationKind.PrivateKey, ManagedKeyId = Guid.NewGuid(),
        }.Apply(noteProfile, noteProfile.Id);
        Harness.Equal<string?>(null, cleaned.ImportNote, "关联密钥后应清掉「连接前请选择本机私钥。」");

        Harness.Pass("Lossless.ApplyKeepsKeyPathRules");
    }

    private static void ApplyKeepsRequiresProxy()
    {
        var pending = new ServerProfile(Guid.NewGuid(), "p", "192.0.2.1", 22, "root", RequiresProxy: true);
        var unchanged = new ConnectionDraft { Name = "p2", Host = pending.Host, Port = 22, Username = "root" }
            .Apply(pending, pending.Id);
        Harness.Check(unchanged.RequiresProxy, "未确认直连时应保留 RequiresProxy（红线 R4）");

        var confirmed = new ConnectionDraft
        {
            Name = "p2", Host = pending.Host, Port = 22, Username = "root", ConfirmDirect = true,
        }.Apply(pending, pending.Id);
        Harness.Check(!confirmed.RequiresProxy, "显式确认直连后应清除 RequiresProxy（与桌面 ConfirmDirect 同义）");

        Harness.Pass("Lossless.ApplyKeepsRequiresProxy");
    }

    private static void WorkspaceRoundTripPreservesVlessNodes()
    {
        string root = Harness.Temp("vless");
        try
        {
            var directory = Path.Combine(root, "Data");
            Directory.CreateDirectory(directory);
            using var vault = MobileVaultGuard.Create(directory, VaultCredential.Master(HeaderPassword));
            PortableCredentials.Create(directory, vault);
            var store = new WorkspaceStore(directory, vault);

            var route = new RouteSettings(RouteKind.Vless, "203.0.113.7", 8443, ProtectedNode: "dmxlc3M6Ly9wcmVzZXJ2ZQ==");
            var workspace = new Workspace();
            workspace.Groups.Add(new ServerGroup(Guid.NewGuid(), "节点组"));
            workspace.Servers.Add(new ServerProfile(Guid.NewGuid(), "via-node", "192.0.2.50", 22, "root",
                workspace.Groups[0].Id, Route: route));
            // 用户手起的名字与备注（只存在于 JSON，CollectVlessNodes 无法重建）
            workspace.AddVlessNode(new SavedVlessNode("香港落地", route, "生产专用，勿删"));
            store.Save(workspace);

            var repository = new ConnectionRepository(new CoreWorkspacePersistence(store));
            var server = repository.Workspace.Servers.Single();
            repository.Update(server, new ConnectionDraft
            {
                Name = "via-node-2", Host = server.Host, Port = server.Port, Username = server.Username, GroupId = server.GroupId,
            }, _ => true);

            var reloaded = store.Load();
            var node = reloaded.VlessNodes.Single(n => n.Route == route);
            Harness.Equal("香港落地", node.Name, "VLESS 节点名必须保留（红线 R3）");
            Harness.Equal("生产专用，勿删", node.Notes, "VLESS 备注必须保留");
            Harness.Equal(route, reloaded.Servers.Single().Route, "连接上的 VLESS 配置必须保留");

            Harness.Pass("Lossless.WorkspaceRoundTripPreservesVlessNodes");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void UnknownFieldAuditAndMerge()
    {
        var original = JsonNode.Parse("""
        {
          "groups": [ { "id": "b38b0f42-1e3c-4f27-9f9d-1c1f0d3f3f11", "name": "G", "parentId": null, "color": "blue" } ],
          "servers": [
            {
              "id": "0f3b0e4a-2c7d-4d1c-9a51-1f0a6f3f0000",
              "name": "s", "host": "192.0.2.1", "port": 22, "username": "root",
              "route": { "kind": "Vless", "host": "203.0.113.1", "port": 443, "protectedNode": "x", "sni": "example.org" },
              "desktopOnlyFlag": true
            }
          ],
          "deletedServers": [], "deletedGroups": [], "deletedAt": {}, "vlessNodes": []
        }
        """)!.AsObject();

        var audit = WorkspaceJsonMerge.Audit(original);
        Harness.Check(audit.Fields.Contains("groups[0].color"), "应审计出分组未知字段");
        Harness.Check(audit.Fields.Contains("servers[0].desktopOnlyFlag"), "应审计出连接未知字段");
        Harness.Check(audit.Fields.Contains("servers[0].route.sni"), "应审计出路由未知字段");

        var updated = JsonNode.Parse("""
        {
          "groups": [ { "id": "b38b0f42-1e3c-4f27-9f9d-1c1f0d3f3f11", "name": "G2", "parentId": null } ],
          "servers": [
            {
              "id": "0f3b0e4a-2c7d-4d1c-9a51-1f0a6f3f0000",
              "name": "s2", "host": "192.0.2.1", "port": 22, "username": "root",
              "route": { "kind": "Vless", "host": "203.0.113.1", "port": 443, "protectedNode": "x" },
              "requiresProxy": false
            }
          ],
          "deletedServers": [], "deletedGroups": [], "deletedAt": {}, "vlessNodes": []
        }
        """)!.AsObject();

        var merged = WorkspaceJsonMerge.Merge(original, updated);
        Harness.Equal("blue", merged["groups"]![0]!["color"]!.GetValue<string>(), "分组未知字段应被保留");
        Harness.Equal("G2", merged["groups"]![0]!["name"]!.GetValue<string>(), "已知字段应使用新值");
        Harness.Check(merged["servers"]![0]!["desktopOnlyFlag"]!.GetValue<bool>(), "连接未知字段应被保留");
        Harness.Equal("example.org", merged["servers"]![0]!["route"]!["sni"]!.GetValue<string>(), "路由未知字段应被保留");
        Harness.Equal("s2", merged["servers"]![0]!["name"]!.GetValue<string>(), "已知字段应使用新值");

        Harness.Pass("Lossless.UnknownFieldAuditAndMerge");
    }

    private static void PreservingWriterRoundTripsWithCore()
    {
        string root = Harness.Temp("merge-writer");
        try
        {
            var directory = Path.Combine(root, "Data");
            Directory.CreateDirectory(directory);
            using var vault = MobileVaultGuard.Create(directory, VaultCredential.Master(HeaderPassword));
            PortableCredentials.Create(directory, vault);
            var store = new WorkspaceStore(directory, vault);
            var workspace = new Workspace();
            workspace.Servers.Add(new ServerProfile(Guid.NewGuid(), "a", "192.0.2.1", 22, "root"));
            store.Save(workspace);   // Core 写

            var preserving = new PreservingWorkspacePersistence(store, vault);
            Harness.Check(preserving.Audit().IsClean, "Core 写出的文件不应有未知字段");
            var loaded = preserving.Load();   // 我们读 Core 的格式
            Harness.Equal(1, loaded.Servers.Count, "应能读 Core 写出的文件");

            loaded.Servers[0] = loaded.Servers[0] with { Name = "b" };
            preserving.Save(loaded);          // 我们写

            var reread = store.Load();        // Core 读我们的格式
            Harness.Equal("b", reread.Servers.Single().Name, "Core 应能读回我们写的文件");
            Harness.Check(File.Exists(Path.Combine(directory, "connections.apx.bak")),
                "保真写入应保留 .bak（与 JsonFile.Write(keepPrevious: true) 一致）");

            Harness.Pass("Lossless.PreservingWriterRoundTripsWithCore");
        }
        finally { Harness.Cleanup(root); }
    }

    private static void CapabilitiesMarkDesktopOnly()
    {
        var workspace = new Workspace();
        var ssh = new ServerProfile(Guid.NewGuid(), "s", "192.0.2.1", 22, "root");
        var rdp = new ServerProfile(Guid.NewGuid(), "r", "192.0.2.2", 3389, "demo", Protocol: ProtocolKind.Rdp);
        var vless = new ServerProfile(Guid.NewGuid(), "v", "192.0.2.3", 22, "root",
            Route: new RouteSettings(RouteKind.Vless, "203.0.113.1", 443, ProtectedNode: "x"));
        var relay = new ServerProfile(Guid.NewGuid(), "t", "192.0.2.4", 22, "root",
            Route: new RouteSettings(RouteKind.TcpRelay, "198.51.100.1", 9000));
        var fileKey = new ServerProfile(Guid.NewGuid(), "f", "192.0.2.5", 22, "root",
            Authentication: AuthenticationKind.PrivateKey, KeyPath: @"C:\keys\id_rsa");
        var jump = new ServerProfile(Guid.NewGuid(), "j", "192.0.2.6", 22, "root");
        var viaJump = new ServerProfile(Guid.NewGuid(), "vj", "192.0.2.7", 22, "root",
            Route: new RouteSettings(RouteKind.Jump, JumpId: jump.Id));

        workspace.Servers.AddRange([ssh, rdp, vless, relay, fileKey, jump, viaJump]);

        Harness.Check(ConnectionCapabilities.Check(ssh, workspace).CanConnect, "直连 SSH 应可用");
        Harness.Check(!ConnectionCapabilities.Check(rdp, workspace).CanConnect, "RDP 应判为桌面专属");
        Harness.Equal(ConnectionCapabilities.RdpReasonKey, ConnectionCapabilities.Check(rdp, workspace).ReasonKey,
            "RDP 应复用 Core 原文（SshTransport.cs:95）");
        Harness.Check(!ConnectionCapabilities.Check(vless, workspace).CanConnect, "VLESS 应判为桌面专属");
        Harness.Check(ConnectionCapabilities.Check(relay, workspace).CanConnect, "TcpRelay 是纯 TCP 转发，移动端可用");
        Harness.Check(!ConnectionCapabilities.Check(fileKey, workspace).CanConnect, "桌面文件私钥应判为桌面专属");
        Harness.Check(ConnectionCapabilities.Check(viaJump, workspace).CanConnect, "指向直连 SSH 的跳板应可用");

        Harness.Check(!ConnectionCapabilities.CanEditRoute(vless), "VLESS 的路由区块应只读");
        Harness.Check(ConnectionCapabilities.CanEditRoute(relay), "TcpRelay 应可编辑");
        Harness.Check(!ConnectionCapabilities.CanEditProtocol(rdp), "协议永不可切换");

        Harness.Pass("Lossless.CapabilitiesMarkDesktopOnly");
    }

    /// <summary>端到端验证「登录身份变化 → 旧凭据失去、新凭据可用」，这是 F3 的可执行断言。</summary>
    private static void CredentialIdentityMatchesCore()
    {
        string root = Harness.Temp("cred");
        try
        {
            var directory = Path.Combine(root, "Data");
            Directory.CreateDirectory(directory);
            using var vault = MobileVaultGuard.Create(directory, VaultCredential.Master(HeaderPassword));
            var inner = PortableCredentials.Create(directory, vault);

            var original = new ServerProfile(Guid.NewGuid(), "c", "192.0.2.1", 22, "root");
            var renamed = original with { Name = "c2" };
            var moved = original with { Host = "192.0.2.9" };

            Harness.Check(ConnectionEditorService.SameCredentialIdentity(original, renamed),
                "只改名字不应视为登录身份变化（否则会删掉刚存的密码）");
            Harness.Check(!ConnectionEditorService.SameCredentialIdentity(original, moved), "改地址应视为身份变化");

            inner.Save(original, "secret-1");
            Harness.Check(inner.HasPassword(original), "应能读到已保存密码");
            Harness.Check(inner.Read(renamed) == "secret-1", "改名后同一 identity 仍应读到密码");
            Harness.Equal<string?>(null, inner.Read(moved), "地址变化后旧 identity 不应命中");

            Harness.Pass("Lossless.CredentialIdentityMatchesCore");
        }
        finally { Harness.Cleanup(root); }
    }
}
