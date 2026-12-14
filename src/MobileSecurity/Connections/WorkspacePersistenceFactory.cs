// src/MobileSecurity/Connections/WorkspacePersistenceFactory.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

public enum UnknownFieldPolicy
{
    /// <summary>默认：Core 直存（未知字段会丢，但零重复实现风险）。</summary>
    CoreOnly,

    /// <summary>先审计：发现有未知字段才启用保真写入。</summary>
    AutoPreserve,
}

public static class WorkspacePersistenceFactory
{
    public static IWorkspacePersistence Create(WorkspaceStore store, PortableVault vault, UnknownFieldPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(vault);
        return policy switch
        {
            UnknownFieldPolicy.CoreOnly => new CoreWorkspacePersistence(store),
            UnknownFieldPolicy.AutoPreserve => new PreservingWorkspacePersistence(store, vault),
            _ => throw new ArgumentOutOfRangeException(nameof(policy)),
        };
    }
}
