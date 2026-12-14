namespace ApexShell.Mobile.Platform;

/// <summary>
/// 页面生命周期内构造的 <see cref="TerminalTabHost"/> 的持有者（T11 裁定 C-02）。
/// 解决 MAUI DI 构造期拿不到页面 Layout 与 Page 实例的限制，并通过 <see cref="HostAttached"/>
/// 在解锁并装配终端页后通知网关延迟接线。
/// </summary>
internal sealed class TerminalHostRegistry
{
    private readonly object gate = new();
    private TerminalTabHost? current;

    internal event Action<TerminalTabHost>? HostAttached;

    internal void Set(TerminalTabHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (gate) current = host;
        HostAttached?.Invoke(host);
    }

    internal TerminalTabHost? TryGet()
    {
        lock (gate) return current;
    }

    internal TerminalTabHost Require()
    {
        lock (gate)
            return current ?? throw new InvalidOperationException("终端宿主尚未随页面装配完成，无法在页面加载前解析。");
    }

    internal void Clear()
    {
        lock (gate) current = null;
    }
}
