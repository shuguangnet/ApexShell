// src/Mobile/Platform/Lifecycle/MauiNetworkMonitor.cs（新增）
using ApexShell.Mobile.Security.Resilience;
using Microsoft.Maui.Networking;

namespace ApexShell.Mobile.Platform.Lifecycle;

/// <summary>
/// <c>Connectivity.Current</c> → <see cref="NetworkStateSnapshot"/> 的唯一适配点。
/// <para>
/// <b>判定口径（写死，避免"弱网被当成离线"）</b>：
/// <list type="bullet">
/// <item><c>Internet</c> / <c>ConstrainedInternet</c> → 在线（后者是"受限网络"，SSH 通常仍可连，属弱网）；</item>
/// <item><c>Local</c> → **在线**（连的是局域网内的服务器，这是合法场景，不能判离线）；</item>
/// <item><c>None</c> / <c>Unknown</c> → 离线。</item>
/// </list>
/// </para>
/// <para>
/// <b>计量网络</b>：蜂窝、以及"在线但既非 Wi-Fi 也非以太网"的情况（例如 Android 热点/未知类型）
/// 都算计量。这只会让 T9 采样更省，不会影响终端。
/// </para>
/// <para>
/// <b>待编译核实（M-T10-5）</b>：<c>ConnectionProfile</c> 的成员名是 <c>WiFi</c>（大写 F）而不是
/// <c>Wifi</c>；`NetworkAccess` 的五个成员。这两者都是 MAUI Essentials 的公开枚举，
/// T2/T6 已核实过 `MainThread`/`IDispatcher` 同包，属"同一程序集、文档已核实"级别（§5.4 B 类）。
/// </para>
/// </summary>
internal sealed class MauiNetworkMonitor : IDisposable
{
    private readonly Action<NetworkStateSnapshot> onChange;
    private readonly Func<long> tick;
    private int started;
    private int disposed;

    internal MauiNetworkMonitor(Action<NetworkStateSnapshot> onChange, Func<long>? tick = null)
    {
        this.onChange = onChange ?? throw new ArgumentNullException(nameof(onChange));
        this.tick = tick ?? static () => Environment.TickCount64;
    }

    /// <summary>当前快照（可在任意线程调用；不做缓存，直接读平台）。</summary>
    internal NetworkStateSnapshot Current => Capture();

    internal void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        try
        {
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
        }
        catch (Exception error) when (error is InvalidOperationException or NotImplementedException)
        {
            // 极少数平台实现不提供 Connectivity：保持"未知离线"，不抛。
            return;
        }
        // 首帧：让上游立刻知道当前网络（否则第一次切换前 metered 一直是 false）。
        onChange(Capture());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged; }
        catch (Exception error) when (error is InvalidOperationException or NotImplementedException) { }
    }

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e) => onChange(Capture());

    private NetworkStateSnapshot Capture()
    {
        NetworkAccess access;
        IEnumerable<ConnectionProfile> profiles;
        try
        {
            IConnectivity connectivity = Connectivity.Current;
            access = connectivity.NetworkAccess;
            profiles = connectivity.ConnectionProfiles;
        }
        catch (Exception error) when (error is InvalidOperationException or NotImplementedException)
        {
            return NetworkStateSnapshot.Offline with { Timestamp = tick() };
        }

        ConnectionProfile[] list = profiles as ConnectionProfile[] ?? profiles.ToArray();
        bool online = access is NetworkAccess.Internet or NetworkAccess.ConstrainedInternet or NetworkAccess.Local;
        bool cellular = list.Contains(ConnectionProfile.Cellular);
        bool wifi = list.Contains(ConnectionProfile.WiFi);
        bool ethernet = list.Contains(ConnectionProfile.Ethernet);

        NetworkKind kind =
            cellular ? NetworkKind.Cellular :
            wifi ? NetworkKind.Wifi :
            ethernet ? NetworkKind.Ethernet :
            online ? NetworkKind.Other : NetworkKind.None;

        bool metered = cellular || (online && !wifi && !ethernet);
        return new NetworkStateSnapshot(online, kind, metered, tick());
    }
}
