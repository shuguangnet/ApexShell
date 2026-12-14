// src/Mobile/Features/Connections/ConnectionEditorViewModel.cs（新增，MAUI 层）
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ApexShell.Mobile.Security;
using SshWorkbench.Core;

namespace ApexShell.Mobile.Features.Connections;

/// <summary>
/// 连接编辑器。**所有业务判断都在 <see cref="ConnectionEditorService"/> 与
/// <see cref="ConnectionCapabilities"/> 里**，这里只做：字段搬运、错误聚焦、可用性提示。
/// </summary>
public sealed class ConnectionEditorViewModel : INotifyPropertyChanged
{
    public sealed record GroupChoice(Guid? Id, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed record JumpChoice(Guid Id, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed record KeyChoice(Guid Id, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>UI 的路由选项（比 Core 的 <see cref="RouteKind"/> 少 Vless：移动端不能选它）。</summary>
    public sealed record RouteChoice(RouteKind Kind, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly ConnectionEditorService service;
    private readonly MobileCredentials credentials;
    private readonly Workspace workspace;
    private readonly ServerProfile? original;
    private readonly Action<ConnectionSaveResult>? onSaved;

    private string name = "";
    private string host = "";
    private string port = "22";
    private string username = "";
    private string encoding = "utf-8";
    private string? notes;
    private bool enableExecChannel = true;
    private GroupChoice? group;
    private bool useKey;
    private KeyChoice? selectedKey;
    private string password = "";
    private bool clearSavedSecret;
    private RouteChoice route = new(RouteKind.Direct, "直连");
    private string proxyHost = "";
    private string proxyPort = "1080";
    private string proxyUser = "";
    private JumpChoice? jump;
    private string? error;
    private bool busy;
    private bool routeSectionEnabled = true;
    private string? desktopBanner;
    private string? availabilityDetail;

    public ConnectionEditorViewModel(ConnectionEditorService service, MobileCredentials credentials, Workspace workspace,
        ServerProfile? original, IEnumerable<GroupChoice> groups, IEnumerable<JumpChoice> jumps, IEnumerable<KeyChoice> keys,
        Action<ConnectionSaveResult>? onSaved = null)
    {
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        this.credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.original = original;
        this.onSaved = onSaved;
        Groups = new ObservableCollection<GroupChoice>(groups);
        Jumps = new ObservableCollection<JumpChoice>(jumps);
        Keys = new ObservableCollection<KeyChoice>(keys);
        Forwards = [];
        Routes =
        [
            new(RouteKind.Direct, MobileStrings.T("直连")),
            new(RouteKind.Http, "HTTP CONNECT"),
            new(RouteKind.Socks4, "SOCKS4"),
            new(RouteKind.Socks5, "SOCKS5"),
            new(RouteKind.Jump, MobileStrings.T("SSH 跳板机")),
            new(RouteKind.TcpRelay, MobileStrings.T("双边 TCP 加速（自建中继）")),
        ];
        SaveCommand = new Command(async () => await SaveAsync(), () => !busy);
        Load(original);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<GroupChoice> Groups { get; }
    public ObservableCollection<JumpChoice> Jumps { get; }
    public ObservableCollection<KeyChoice> Keys { get; }
    public ObservableCollection<PortMappingRow> Forwards { get; }
    public IReadOnlyList<RouteChoice> Routes { get; }
    public ICommand SaveCommand { get; }

    public bool IsNew => original is null;
    public string Title => original is null ? MobileStrings.T("新建连接") : MobileStrings.T("编辑连接");
    public bool HasSavedPassword { get; private set; }
    public bool ShowClearSavedPassword => HasSavedPassword && original?.Protocol == ProtocolKind.Rdp;
    public bool ShowPassword => !useKey && (original?.Protocol ?? ProtocolKind.Ssh) == ProtocolKind.Ssh;
    public bool IsDesktopOnly => !string.IsNullOrEmpty(desktopBanner);
    public bool CanEditRoute => routeSectionEnabled;

    // ── 绑定字段 ──────────────────────────────────────────────────────────────
    public string Name { get => name; set => Set(ref name, value); }
    public string Host { get => host; set => Set(ref host, value); }
    public string PortText { get => port; set => Set(ref port, value); }
    public string Username { get => username; set => Set(ref username, value); }
    public string Encoding { get => encoding; set => Set(ref encoding, value); }
    public string? Notes { get => notes; set => Set(ref notes, value); }
    public bool EnableExecChannel { get => enableExecChannel; set => Set(ref enableExecChannel, value); }
    public GroupChoice? SelectedGroup { get => group; set => Set(ref group, value); }
    public bool UseKey { get => useKey; set { if (Set(ref useKey, value)) Raise(nameof(ShowPassword)); } }
    public KeyChoice? SelectedKey { get => selectedKey; set => Set(ref selectedKey, value); }
    public string Password { get => password; set { if (Set(ref password, value)) Raise(nameof(CanSave)); } }
    public bool ClearSavedPassword { get => clearSavedSecret; set => Set(ref clearSavedSecret, value); }
    public RouteChoice SelectedRoute
    {
        get => route;
        set { if (Set(ref route, value)) OnRouteChanged(); }
    }
    public string ProxyHost { get => proxyHost; set => Set(ref proxyHost, value); }
    public string ProxyPort { get => proxyPort; set => Set(ref proxyPort, value); }
    public string ProxyUser { get => proxyUser; set => Set(ref proxyUser, value); }
    public JumpChoice? SelectedJump { get => jump; set => Set(ref jump, value); }
    public string? Error { get => error; set { if (Set(ref error, value)) Raise(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(error);
    public bool Busy { get => busy; set { if (Set(ref busy, value)) ((Command)SaveCommand).ChangeCanExecute(); } }
    public string? DesktopBanner { get => desktopBanner; private set { if (Set(ref desktopBanner, value)) Raise(nameof(IsDesktopOnly)); } }
    public string? AvailabilityDetail { get => availabilityDetail; private set => Set(ref availabilityDetail, value); }
    public bool CanSave => !busy && (!ShowPassword || password.Length > 0 || HasSavedPassword || original is null);

    // ── 初始化 ────────────────────────────────────────────────────────────────
    private void Load(ServerProfile? profile)
    {
        if (profile is null)
        {
            SelectedGroup = Groups.FirstOrDefault(g => g.Id is null);
            return;
        }

        name = profile.Name;
        host = profile.Host;
        port = profile.Port.ToString();
        username = profile.Username;
        encoding = profile.Encoding;
        notes = profile.Notes;
        enableExecChannel = profile.EnableExecChannel;
        SelectedGroup = Groups.FirstOrDefault(g => g.Id == profile.GroupId) ?? Groups.FirstOrDefault();
        useKey = profile.Authentication == AuthenticationKind.PrivateKey;
        selectedKey = profile.ManagedKeyId is Guid id ? Keys.FirstOrDefault(k => k.Id == id) : null;

        // 路由：VLESS 不在选项里 → 保持原值但禁用整个区块（红线 R2）。
        var kind = profile.Route?.Kind ?? RouteKind.Direct;
        if (kind == RouteKind.Vless)
        {
            routeSectionEnabled = false;
            route = new RouteChoice(RouteKind.Vless, "VLESS");
        }
        else
        {
            route = Routes.FirstOrDefault(r => r.Kind == kind) ?? Routes[0];
            proxyHost = profile.Route?.Host ?? "";
            proxyPort = (profile.Route?.Port ?? 0) is > 0 and var p ? p.ToString() : "1080";
            proxyUser = profile.Route?.User ?? "";
            jump = profile.Route?.JumpId is Guid jumpId ? Jumps.FirstOrDefault(j => j.Id == jumpId) : null;
        }

        foreach (var rule in profile.Forwards ?? []) Forwards.Add(new PortMappingRow(rule.Remote, rule.Port, rule.Destination, rule.DestinationPort));

        var availability = ConnectionCapabilities.Check(profile, workspace);
        DesktopBanner = availability.CanConnect ? null : MobileStrings.T(availability.ReasonKey!);
        AvailabilityDetail = availability.DetailKey is { } detail ? MobileStrings.T(detail) : null;
        // T3 §0.2 F1：移动 UI 直接依赖 MobileCredentials 具体类型（不走 is PortableCredentials）。
        // 凭据文件损坏/无法解密时按「没有已保存密码」处理，不能因此阻止编辑。
        try { HasSavedPassword = credentials.HasPassword(profile); }
        catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
        { HasSavedPassword = false; }
        RaiseAll();
    }

    private void OnRouteChanged()
    {
        Error = null;
        Raise(nameof(ShowProxyFields));
        Raise(nameof(ShowJumpFields));
    }

    public bool ShowProxyFields => SelectedRoute.Kind is RouteKind.Http or RouteKind.Socks4 or RouteKind.Socks5 or RouteKind.TcpRelay;
    public bool ShowJumpFields => SelectedRoute.Kind == RouteKind.Jump;

    // ── 保存 ──────────────────────────────────────────────────────────────────
    public async Task SaveAsync()
    {
        if (Busy) return;
        Busy = true;
        Error = null;
        try
        {
            if (!int.TryParse(PortText, out int number) || number is < 1 or > 65535)
            {
                Error = MobileStrings.T("端口须在 1 到 65535 之间。");
                return;
            }
            if (ShowProxyFields && (!int.TryParse(ProxyPort, out int proxyNumber) || proxyNumber is < 1 or > 65535))
            {
                Error = MobileStrings.T("请填写正确的代理端口。");
                return;
            }

            var draft = BuildDraft(number);
            var result = await Task.Run(() => service.Save(new ConnectionSaveRequest(original, draft, PasswordOrNull(), ClearSavedPassword)));
            if (result.Status == ConnectionSaveStatus.Saved || result.Status == ConnectionSaveStatus.SecretSaveFailed)
            {
                Password = "";
                onSaved?.Invoke(result);
            }
            Error = result.Message;
            if (result.Status == ConnectionSaveStatus.NeedsSecret) Raise(nameof(NeedsSecretFocus));
        }
        finally { Busy = false; }
    }

    public bool NeedsSecretFocus { get; private set; }

    private string? PasswordOrNull() => string.IsNullOrEmpty(password) ? null : password;

    private ConnectionDraft BuildDraft(int portNumber)
    {
        // 红线 R2/R1 的 UI 侧保证：VLESS 时 RouteMode 必须是 Keep（连 Replace 都不构造）。
        var mode = routeSectionEnabled
            ? SelectedRoute.Kind == RouteKind.Direct ? RouteUpdate.Clear : RouteUpdate.Replace
            : RouteUpdate.Keep;
        var route = mode == RouteUpdate.Replace ? BuildRoute() : null;

        return new ConnectionDraft
        {
            Name = Name,
            Host = Host,
            Port = portNumber,
            Username = Username,
            GroupId = SelectedGroup?.Id,
            Authentication = UseKey ? AuthenticationKind.PrivateKey : AuthenticationKind.Password,
            ManagedKeyId = UseKey ? SelectedKey?.Id : null,
            Encoding = Encoding,
            Notes = Notes,
            EnableExecChannel = EnableExecChannel,
            RouteMode = mode,
            Route = route,
            ForwardsMode = Forwards.Count == 0
                ? (original?.Forwards is { Length: > 0 } ? ForwardsUpdate.Clear : ForwardsUpdate.Keep)
                : ForwardsUpdate.Replace,
            Forwards = Forwards.Count == 0 ? null : Forwards.Select(row => row.ToMapping()).ToArray(),
            ConfirmDirect = false,
            Protocol = ProtocolKind.Ssh,
        };
    }

    private RouteSettings BuildRoute() => SelectedRoute.Kind switch
    {
        RouteKind.Direct => new RouteSettings(RouteKind.Direct),
        RouteKind.Jump => new RouteSettings(RouteKind.Jump, JumpId: SelectedJump?.Id
            ?? throw new ArgumentException(MobileStrings.T("请选择跳板机。"))),
        RouteKind.TcpRelay => new RouteSettings(RouteKind.TcpRelay, ProxyHost, int.Parse(ProxyPort)),
        _ => new RouteSettings(SelectedRoute.Kind, ProxyHost, int.Parse(ProxyPort), ProxyUser),
    };

    private void RaiseAll()
    {
        foreach (var property in typeof(ConnectionEditorViewModel).GetProperties())
            Raise(property.Name);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(property);
        return true;
    }

    private void Raise(string? property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>端口映射的一行。校验交给 <see cref="PortMapping.Validate"/>（Core）。</summary>
public sealed class PortMappingRow(bool remote, int port, string destination, int destinationPort)
{
    public bool Remote { get; set; } = remote;
    public int Port { get; set; } = port;
    public string Destination { get; set; } = destination;
    public int DestinationPort { get; set; } = destinationPort;

    public PortMapping ToMapping()
    {
        var mapping = new PortMapping(Remote, Port, Destination.Trim(), DestinationPort);
        mapping.Validate();
        return mapping;
    }
}
