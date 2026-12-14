// src/MobileSecurity/Resilience/NetworkMonitor.cs（新增）
namespace ApexShell.Mobile.Security.Resilience;

/// <summary>网络类型（平台枚举的**归一化**，不直接暴露 MAUI/Android 类型）。</summary>
public enum NetworkKind
{
    None = 0,
    Wifi = 1,
    Cellular = 2,
    Ethernet = 3,
    Other = 4,
}

/// <summary>
/// 某一时刻的连通性快照。<see cref="Timestamp"/> 用 <c>Environment.TickCount64</c> 语义（毫秒，单调）。
/// </summary>
public readonly record struct NetworkStateSnapshot(bool Online, NetworkKind Kind, bool Metered, long Timestamp)
{
    public static NetworkStateSnapshot Offline { get; } = new(false, NetworkKind.None, false, 0);
}

/// <summary>相邻两次快照之间值得反应的变化。</summary>
public enum NetworkTransition
{
    None = 0,

    /// <summary>离线 → 在线：唤醒所有正在退避的标签立即重试（带防抖）。</summary>
    CameOnline = 1,

    /// <summary>在线 → 离线：不做动作，等下一次恢复。</summary>
    WentOffline = 2,

    /// <summary>Wi-Fi → 蜂窝：联动 T9 把采样间隔切到省流档（<c>SetMeteredNetwork(tabId, true)</c>）。</summary>
    SwitchedToCellular = 3,

    /// <summary>蜂窝 → Wi-Fi：恢复常规采样。</summary>
    SwitchedToWifi = 4,

    /// <summary>其它类型切换（例如以太网/未知）。</summary>
    KindChanged = 5,
}

/// <summary>纯函数转换表（无状态，可直接单测）。</summary>
public static class NetworkTransitions
{
    public static NetworkTransition Classify(NetworkStateSnapshot previous, NetworkStateSnapshot next)
    {
        if (!previous.Online && next.Online) return NetworkTransition.CameOnline;
        if (previous.Online && !next.Online) return NetworkTransition.WentOffline;
        if (!previous.Online && !next.Online) return NetworkTransition.None;
        if (previous.Kind == next.Kind) return NetworkTransition.None;
        if (next.Kind == NetworkKind.Cellular) return NetworkTransition.SwitchedToCellular;
        if (next.Kind == NetworkKind.Wifi) return NetworkTransition.SwitchedToWifi;
        return NetworkTransition.KindChanged;
    }
}

/// <summary>
/// 有状态的变化检测器。<b>刻意无锁</b>：唯一调用方是
/// <see cref="SessionReconnectCoordinator"/>，它在自己的 <c>gate</c> 内调用本类，
/// 避免"锁里套锁"（T10 并发纪律第 1 条）。单测可单线程直接驱动。
/// </summary>
public sealed class NetworkChangeDetector
{
    private NetworkStateSnapshot current = NetworkStateSnapshot.Offline;

    public NetworkStateSnapshot Current => current;

    public void Reset(NetworkStateSnapshot snapshot) => current = snapshot;

    public NetworkTransition Apply(NetworkStateSnapshot next)
    {
        NetworkTransition transition = NetworkTransitions.Classify(current, next);
        current = next;
        return transition;
    }
}
