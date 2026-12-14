// src/MobileSecurity/Connections/ConnectionDraft.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>网络路径的更新意图。**默认 Keep**：不改 = 原样继承（红线 R1/R2）。</summary>
public enum RouteUpdate
{
    Keep,
    Replace,
    Clear,
}

/// <summary>端口映射的更新意图。默认 Keep（红线 R1）。</summary>
public enum ForwardsUpdate
{
    Keep,
    Replace,
    Clear,
}

/// <summary>
/// 移动端连接编辑器的**唯一提交载体**。
/// <para>
/// 设计要点（对应 §1.7 的红线）：
/// <list type="number">
/// <item>字段集刻意**缩小**到移动端真正能编辑的 9 项；`Protocol`/`Route`/`RdpDisplay`/`ImportId`/
///       `ImportNote`/`KeyPath` 不在其中，因此不存在「忘记透传」的可能。</item>
/// <item><see cref="RouteUpdate"/> 与 <see cref="ForwardsUpdate"/> 默认 <c>Keep</c>：
///       编辑器没有渲染 VLESS 面板时，草稿值就是 Keep，保存后原配置逐字节保留。</item>
/// <item><see cref="Apply"/> 抛出的所有异常都在保存前发生，绝不「先写坏再报错」。</item>
/// </list>
/// </para>
/// </summary>
public sealed record ConnectionDraft
{
    public required string Name { get; init; }
    public required string Host { get; init; }
    public required int Port { get; init; }
    public string Username { get; init; } = "";
    public Guid? GroupId { get; init; }

    public AuthenticationKind Authentication { get; init; } = AuthenticationKind.Password;
    public Guid? ManagedKeyId { get; init; }
    public string Encoding { get; init; } = "utf-8";
    public string? Notes { get; init; }
    public bool EnableExecChannel { get; init; } = true;

    /// <summary>仅在 <see cref="RouteUpdate.Replace"/> 时生效。禁止 <see cref="RouteKind.Vless"/>（红线 R5）。</summary>
    public RouteSettings? Route { get; init; }

    public RouteUpdate RouteMode { get; init; } = RouteUpdate.Keep;

    public PortMapping[]? Forwards { get; init; }
    public ForwardsUpdate ForwardsMode { get; init; } = ForwardsUpdate.Keep;

    /// <summary>用户显式确认「不需要代理、可以直连」。语义与桌面 <c>ConfirmDirect</c> 一致。</summary>
    public bool ConfirmDirect { get; init; }

    /// <summary>新建时使用的协议。移动端只允许 <see cref="ProtocolKind.Ssh"/>。</summary>
    public ProtocolKind Protocol { get; init; } = ProtocolKind.Ssh;

    /// <summary>
    /// 由草稿 + 原连接生成最终 profile。
    /// <para>
    /// <paramref name="original"/> 为 null 表示新建。新建路径**不接受** RDP 或 VLESS（红线 R5）：
    /// 这两类配置必须由桌面端建立一次，移动端只做读取与保留。
    /// </para>
    /// </summary>
    public ServerProfile Apply(ServerProfile? original, Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("连接标识不能为空。");

        var name = (Name ?? string.Empty).Trim();
        var host = ServerProfile.NormalizeHost(Host ?? string.Empty);
        if (Port is < 1 or > 65535) throw new ArgumentException("端口须在 1 到 65535 之间。");
        if (name.Length == 0) name = host;
        if (name.Length > 256) throw new ArgumentException("连接名称不能超过 256 个字符。");
        if (name.Any(char.IsControl)) throw new ArgumentException("连接名称包含无效字符。");
        if (Username.Any(char.IsControl)) throw new ArgumentException("用户名包含无效字符。");

        var protocol = original?.Protocol ?? Protocol;
        if (protocol == ProtocolKind.Rdp && RouteMode == RouteUpdate.Replace && Route is not null)
            throw new ArgumentException("远程桌面的网络路径只能在桌面版修改。");

        var route = RouteMode switch
        {
            RouteUpdate.Keep => original?.Route,
            RouteUpdate.Clear => null,
            RouteUpdate.Replace => ValidateRoute(Route, protocol),
            _ => throw new ArgumentOutOfRangeException(nameof(RouteMode)),
        };

        var forwards = ForwardsMode switch
        {
            ForwardsUpdate.Keep => original?.Forwards,
            ForwardsUpdate.Clear => null,
            ForwardsUpdate.Replace => ValidateForwards(Forwards, protocol),
            _ => throw new ArgumentOutOfRangeException(nameof(ForwardsMode)),
        };

        bool useKey = Authentication == AuthenticationKind.PrivateKey;
        // 红线 D5：KeyPath 只在「认证方式变化」或「显式选择/取消库内密钥」时才改写。
        bool authenticationChanged = original is not null && original.Authentication != Authentication;
        bool keySelectionChanged = ManagedKeyId != (original?.ManagedKeyId ?? null);
        string? keyPath = original?.KeyPath;
        if (authenticationChanged || keySelectionChanged)
            keyPath = useKey && ManagedKeyId is null ? null : null;   // 移动端不产生文件路径
        if (!useKey) keyPath = null;

        // 红线 R4：RequiresProxy 只能被「用户显式确认直连且确实没有网络路径」清除。
        // 与桌面 ServerEditor.xaml.cs:207 逐字同构：original?.RequiresProxy == true && ConfirmDirect != true && route is null。
        bool requiresProxy = original?.RequiresProxy == true && !ConfirmDirect && route is null;

        var profile = original is null
            ? new ServerProfile(id, name, host, Port, Username.Trim(), GroupId,
                Authentication, keyPath, Encoding, Protocol: protocol, Route: route, Forwards: forwards,
                ManagedKeyId: useKey ? ManagedKeyId : null, Notes: Notes, EnableExecChannel: EnableExecChannel)
            : original with
            {
                Name = name,
                Host = host,
                Port = Port,
                Username = Username.Trim(),
                GroupId = GroupId,
                Authentication = Authentication,
                KeyPath = keyPath,
                Encoding = Encoding,
                Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes,
                EnableExecChannel = EnableExecChannel,
                ManagedKeyId = useKey ? ManagedKeyId : null,
                Route = route,
                Forwards = forwards,
                RequiresProxy = requiresProxy,
                // 刻意**不写**：Id、Protocol、RdpDisplay、ImportId、ImportNote —— 原样继承（红线 R1/R4）。
            };

        if (original is not null && useKey && ManagedKeyId is not null)
            profile = profile with { ImportNote = TrimMissingKeyNote(profile.ImportNote) };

        return profile;
    }

    /// <summary>桌面在关联私钥时会清掉导入提示（MainWindow.xaml.cs:728），移动端同样处理。</summary>
    private static string? TrimMissingKeyNote(string? note)
    {
        var trimmed = note?.Replace(FinalShellImporter.MissingKeyNote, string.Empty).Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static RouteSettings? ValidateRoute(RouteSettings? route, ProtocolKind protocol)
    {
        if (route is null) return null;
        if (route.Kind == RouteKind.Vless)
            throw new ArgumentException("移动端不能新建或修改 VLESS 节点，请使用桌面版设置。");
        if (protocol == ProtocolKind.Rdp && route.Kind is not (RouteKind.Direct or RouteKind.Vless))
            throw new ArgumentException("远程桌面仅支持直连或 VLESS，请重新选择。");
        return route.Kind switch
        {
            RouteKind.Direct => new RouteSettings(RouteKind.Direct),
            RouteKind.Jump => route.JumpId is Guid id
                ? new RouteSettings(RouteKind.Jump, JumpId: id)
                : throw new ArgumentException("请选择跳板机。"),
            RouteKind.Http or RouteKind.Socks4 or RouteKind.Socks5 =>
                new RouteSettings(route.Kind, ServerProfile.NormalizeHost(route.Host),
                    route.Port is >= 1 and <= 65535 ? route.Port : throw new ArgumentException("请填写正确的代理端口。"),
                    route.User?.Trim() ?? string.Empty),
            RouteKind.TcpRelay =>
                new RouteSettings(RouteKind.TcpRelay, ServerProfile.NormalizeHost(route.Host),
                    route.Port is >= 1 and <= 65535 ? route.Port : throw new ArgumentException("中继端口须在 1 到 65535 之间。")),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    private static PortMapping[]? ValidateForwards(PortMapping[]? forwards, ProtocolKind protocol)
    {
        if (forwards is null || forwards.Length == 0) return null;
        if (protocol == ProtocolKind.Rdp) throw new ArgumentException("远程桌面不支持端口映射。");
        if (forwards.Length > 64) throw new ArgumentException("单个连接最多 64 条端口映射。");
        foreach (var rule in forwards) rule.Validate();
        // 桌面在 Dialogs.Network.cs:217 拒绝同侧重复监听端口。
        if (forwards.GroupBy(rule => (rule.Port, rule.Remote)).Any(group => group.Count() > 1))
            throw new ArgumentException("同一侧有重复的监听端口。");
        return [.. forwards];
    }
}
