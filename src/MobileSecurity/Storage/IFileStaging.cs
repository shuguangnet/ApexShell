// src/MobileSecurity/Storage/IFileStaging.cs（新增）
using System.Globalization;

namespace ApexShell.Mobile.Security;

/// <summary>
/// 暂存层的错误基类。**必须可继承**（<see cref="StagingLimitException"/> 与
/// <see cref="StagingSpaceException"/> 都从它派生），因此不能标 <c>sealed</c>。
/// </summary>
public class StagingException : IOException
{
    public StagingException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>
    /// 人类可读的字节数，供异常消息使用。
    /// <para>
    /// 刻意放在**基类**并且是 <c>static</c>：两个子类都在自己的构造函数初始化器里调用它
    /// （<c>: base($"… {Format(len)} …")</c>），而构造函数初始化器执行时 <c>this</c> 尚不
    /// 可用，只能调用静态成员。若把 Format 放在子类里，初始化器无法调用（CS0120）。
    /// </para>
    /// </summary>
    internal static string Format(long bytes)
    {
        if (bytes < 0) return "-";
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";

        // 1024 进制，最多到 TB；用 InvariantCulture 保证日志/测试断言与区域设置无关。
        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(unit <= 1 ? "0.#" : "0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}

/// <summary>单文件超过 <see cref="IFileStaging.MaxSingleFileBytes"/>。</summary>
public sealed class StagingLimitException : StagingException
{
    public StagingLimitException(long limit, long? actual = null)
        : base(actual is { } size
            // 显式限定基类静态方法：构造函数初始化器里不能引用 this，但可以调基类的 static 成员。
            ? $"文件过大（{StagingException.Format(size)}），单文件上限 {StagingException.Format(limit)}。"
            : $"文件超过单文件上限 {StagingException.Format(limit)}。")
    {
        Limit = limit;
        Actual = actual;
    }

    public long Limit { get; }
    public long? Actual { get; }
}

/// <summary>可用空间不足（含安全余量）。</summary>
public sealed class StagingSpaceException : StagingException
{
    public StagingSpaceException(long required, long available)
        : base($"空间不足：需要 {StagingException.Format(required)}，可用 {StagingException.Format(available)}。")
    {
        Required = required;
        Available = available;
    }

    public long Required { get; }
    public long Available { get; }
}

/// <summary>已就绪的暂存文件（私有目录内的普通路径，可直接交给 RemoteFiles）。</summary>
/// <param name="Path">绝对路径，保证位于 staging 根之内。</param>
/// <param name="Length">实际写入字节数（由复制过程统计，不取自 Length 声明）。</param>
/// <param name="DisplayName">用户可读名字，仅用于提示。</param>
public sealed record StagedFile(string Path, long Length, string DisplayName)
{
    /// <summary>
    /// 目录传输时用于还原相对结构的占位（首版恒为 null，见 §4.1）。
    /// 保留它是为了让「单文件 → 目录」的扩展不需要改契约。
    /// </summary>
    public string? RelativePath { get; init; }
}

public readonly record struct StagingUsage(int Files, long Bytes);

public readonly record struct StagingPurgeResult(int Deleted, int Kept, long Bytes)
{
    public bool ChangedAnything => Deleted != 0;
}

/// <summary>
/// 受控文件暂存。**契约级保证**（每条都有 §5 的测试）：
/// <list type="number">
/// <item>落盘文件名一律由本层生成（时间戳 + GUID），**永不**使用用户/远端提供的名字 → 路径穿越与 Windows 保留名在结构上不可能发生。</item>
/// <item>单文件硬上限 512 MB；即使 <see cref="IFileSource.Length"/> 撒谎，复制过程中也会中止。</item>
/// <item>任何失败/取消路径都会删除自己创建的临时文件（<c>finally</c>）。</item>
/// <item>写入前做空间预检（可用空间 − 安全余量 ≥ 需求）。</item>
/// <item><see cref="Purge"/> 可在冷启动清理孤儿文件，且只删符合自身命名模式的文件。</item>
/// </list>
/// </summary>
public interface IFileStaging
{
    /// <summary>单文件上限（默认 512 MB）。</summary>
    long MaxSingleFileBytes { get; }

    /// <summary>暂存根目录（绝对路径，位于 App 私有 Cache 内）。</summary>
    string Root { get; }

    /// <summary>把来源复制成私有目录里的普通文件。</summary>
    Task<StagedFile> StageAsync(IFileSource source, CancellationToken cancellationToken);

    /// <summary>
    /// 预留一个私有目录内的路径（用于「先把远端文件下载到本地」这类不需要 IFileSource 的场景）。
    /// <paramref name="extension"/> 必须是 <c>.</c> + 1..8 个小写字母数字（例如 <c>".apexbak"</c>）；
    /// 之所以要扩展名：<c>WorkspaceBackup.Export</c> 会校验 <c>.apexbak</c>（WorkspaceBackup.cs:46）。
    /// </summary>
    Task<string> ReserveAsync(string extension, CancellationToken cancellationToken);

    /// <summary>把暂存文件写到用户目标；成功后删除暂存文件（失败则保留，由调用方 Release）。</summary>
    Task CommitAsync(IFileDestination destination, string stagedPath, CancellationToken cancellationToken);

    /// <summary>删除暂存文件（幂等）。</summary>
    void Release(string stagedPath);

    /// <summary>冷启动清扫。<paramref name="olderThan"/> 为 null 表示「全部」。</summary>
    StagingPurgeResult Purge(DateTimeOffset? olderThan = null);

    /// <summary>当前占用（文件数 + 字节数）。</summary>
    StagingUsage Measure();
}
