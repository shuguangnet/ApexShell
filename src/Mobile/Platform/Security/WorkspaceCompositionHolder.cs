using ApexShell.Mobile.Security;

namespace ApexShell.Mobile.Platform.Security;

/// <summary>
/// 已解锁的工作区组合根持有者（T11 裁定 C-06）。
/// 避免在启动时工作区未解锁前由 DI 无条件调用 <c>WorkspaceComposition.Attach</c>。
/// </summary>
internal static class WorkspaceCompositionHolder
{
    private static readonly object gate = new();
    private static WorkspaceComposition? current;

    internal static void Set(WorkspaceComposition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        lock (gate) current = composition;
    }

    internal static WorkspaceComposition? TryGet()
    {
        lock (gate) return current;
    }

    internal static WorkspaceComposition Require()
    {
        lock (gate)
            return current ?? throw new InvalidOperationException("工作区尚未解锁，请先通过解锁页完成主密码验证。");
    }

    internal static void Clear()
    {
        lock (gate) current = null;
    }
}
