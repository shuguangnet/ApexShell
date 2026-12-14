// src/MobileSecurity/Credentials/WorkspaceComposition.cs（新增）
using SshWorkbench.Core;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 移动端组合根。**唯一**允许 new 出 Core 存储对象的地方（对照桌面 MainWindow.xaml.cs:32–46 的装配）。
/// <para>
/// 硬约束：<c>vault</c> 永不为 null。桌面在 <c>Vault == null</c> 时走 <c>WindowsCredentials</c> +
/// 明文 json；移动端<strong>没有</strong>这条分支（T1 §4.4「必须带 vault，禁止 null 模式」）。
/// </para>
/// </summary>
public sealed class WorkspaceComposition : IDisposable
{
    private WorkspaceComposition(string directory, PortableVault vault)
    {
        Directory = directory;
        Vault = vault;
        Store = new WorkspaceStore(directory, vault);
        Credentials = new MobileCredentials(new PortableCredentials(directory, vault));
        KeyLibrary = new SshKeyLibrary(directory, vault);
        Pins = new HostPins(directory, vault);
    }

    public string Directory { get; }
    public PortableVault Vault { get; }
    public WorkspaceStore Store { get; }
    public MobileCredentials Credentials { get; }
    public SshKeyLibrary KeyLibrary { get; }
    public HostPins Pins { get; }

    /// <summary>
    /// 装配。调用方必须已经解锁出 <paramref name="vault"/>（见 <see cref="VaultService"/>）。
    /// 这里不做任何文件创建：创建是 <see cref="WorkspaceBootstrap"/> 的职责。
    /// </summary>
    public static WorkspaceComposition Attach(string directory, PortableVault vault)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(vault);
        string full = Path.GetFullPath(directory);

        // 目录约定必须与桌面一致：…/Data 的父目录是「便携根」，KeyPath 的相对路径以它为基准
        // （Workspace.cs:147 PortableRoot = GetDirectoryName(DirectoryPath)）。
        if (!File.Exists(Path.Combine(full, PortableVault.HeaderFile)))
            throw new IOException("工作区目录缺少 workspace.key，请先通过 WorkspaceBootstrap 初始化。");

        return new WorkspaceComposition(full, vault);
    }

    /// <summary>加载工作区（含 30 天回收与相对路径还原，全部由 Core 完成）。</summary>
    public Workspace LoadWorkspace() => Store.Load();

    public void SaveWorkspace(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        Store.Save(workspace);
    }

    public void Dispose() => Vault.Dispose();
}
