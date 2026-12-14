// src/MobileSecurity/Workspace/IWorkspaceFileSystem.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 目录级事务所需的最小文件系统面。存在的唯一理由是故障注入：
/// 「第二次 Move 抛异常时，旧 Data 必须完好」这条断言无法用真实文件系统稳定复现。
/// 生产实现见 <see cref="SystemWorkspaceFileSystem"/>。
/// </summary>
public interface IWorkspaceFileSystem
{
    bool DirectoryExists(string path);
    bool FileExists(string path);
    void CreateDirectory(string path);

    /// <summary>目标必须不存在（与 <c>Directory.Move</c> 同语义）。</summary>
    void MoveDirectory(string source, string destination);

    void DeleteDirectory(string path, bool recursive);
    string[] EnumerateDirectories(string path);
    string[] EnumerateFiles(string path);

    /// <summary>原子写文本（临时文件 + 覆盖移动）。用于事务标记。</summary>
    void WriteAllTextAtomic(string path, string text);
    string? ReadAllText(string path);
    void DeleteFile(string path);
}

public sealed class SystemWorkspaceFileSystem : IWorkspaceFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path) && !IsLink(path);
    public bool FileExists(string path) => File.Exists(path) && !IsLink(path);
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void MoveDirectory(string source, string destination)
    {
        if (Directory.Exists(destination)) throw new IOException($"目标目录已存在：{destination}");
        Directory.Move(source, destination);
    }

    public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);

    public string[] EnumerateDirectories(string path) => Directory.GetDirectories(path);
    public string[] EnumerateFiles(string path) => Directory.GetFiles(path);

    public void WriteAllTextAtomic(string path, string text)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var stream = new StreamWriter(writer))
            {
                stream.Write(text);
                stream.Flush();
                writer.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public string? ReadAllText(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
    public void DeleteFile(string path) => File.Delete(path);

    /// <summary>
    /// 链接/重解析点检查。T3 §4.1 已指出 <c>FileAttributes.ReparsePoint</c> 在 iOS/Android 上恒为 0，
    /// 因此它在这里**不是安全边界**，只是桌面模拟器与桌面宿主的额外防线。
    /// 移动端的真实边界是「App 私有目录 + 用户单次 URI 授权」。
    /// </summary>
    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }
}
