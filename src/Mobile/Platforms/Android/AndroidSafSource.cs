// src/Mobile/Platforms/Android/AndroidSafSource.cs（新增）
using Android.Content;
using Android.Provider;

namespace ApexShell.Mobile.Platform.Storage;

/// <summary>SAF content:// 来源。只做「打开输入流 + 查显示名/大小」，不复制到任何中间文件。</summary>
internal sealed class AndroidSafSource(Context context, Android.Net.Uri uri) : IFileSource
{
    public string DisplayName => Query(OpenableColumns.DisplayName) ?? uri.LastPathSegment ?? "file";

    public long? Length => Query(OpenableColumns.Size) is { Length: > 0 } size && long.TryParse(size, out var value)
        ? value : null;

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolver = context.ContentResolver
            ?? throw new IOException("无法访问 Android 内容解析器。");
        Stream stream = resolver.OpenInputStream(uri)
            ?? throw new IOException("无法读取所选文件（URI 授权可能已失效）。");
        return Task.FromResult(stream);
    }

    private string? Query(string column)
    {
        try
        {
            using var cursor = context.ContentResolver?.Query(uri, [column], null, null, null);
            if (cursor is null || !cursor.MoveToFirst()) return null;
            int index = cursor.GetColumnIndex(column);
            return index < 0 ? null : cursor.GetString(index);
        }
        catch (Exception error) when (error is Java.Lang.Exception or InvalidOperationException) { return null; }
    }
}

/// <summary>SAF 目标。"wt" 截断写入，避免把旧内容留在用户文件里。</summary>
internal sealed class AndroidSafDestination(Context context, Android.Net.Uri uri) : IFileDestination
{
    public string DisplayName => uri.LastPathSegment ?? "file";

    public Task<Stream> OpenWriteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolver = context.ContentResolver
            ?? throw new IOException("无法访问 Android 内容解析器。");
        Stream stream = resolver.OpenOutputStream(uri, "wt")
            ?? throw new IOException("无法写入所选位置（URI 授权可能已失效）。");
        return Task.FromResult(stream);
    }
}
