using Microsoft.Maui.Graphics;

namespace ApexShell.Mobile.Features.Monitor;

internal enum MonitorTrendKind
{
    Cpu,
    Memory,
    NetworkDown,
    NetworkUp
}

/// <summary>
/// 迷你趋势曲线。**只用 <see cref="IDrawable"/>**（MAUI 内置），零第三方包。
/// <para>
/// 数据点来自 <c>MonitorHistoryRing</c>（固定 60 点）：<see cref="Append"/> 每次采样加一个点，
/// 内部再裁到 <see cref="MaxPoints"/>，因此即使调用方忘记 Reset 也不会无限增长。
/// <see cref="MonitorPoint"/> 的可空字段在这里表现为"断线"（不画 0），
/// 首次采样 / 计数器重置时曲线自然停止，不会伪造一条 0% 的线。
/// </para>
/// </summary>
internal sealed class MonitorTrendDrawable(MonitorTrendKind kind) : IDrawable
{
    private const int MaxPoints = 120;
    private readonly object gate = new();
    private readonly List<MonitorPoint> points = new(MaxPoints);

    public MonitorTrendKind Kind { get; } = kind;

    public void Reset()
    {
        lock (gate) points.Clear();
    }

    public void Load(IEnumerable<MonitorPoint> source)
    {
        lock (gate)
        {
            points.Clear();
            foreach (MonitorPoint point in source) points.Add(point);
            Trim();
        }
    }

    public void Append(MonitorPoint point)
    {
        lock (gate)
        {
            points.Add(point);
            Trim();
        }
    }

    private void Trim()
    {
        int extra = points.Count - MaxPoints;
        if (extra > 0) points.RemoveRange(0, extra);
    }

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        MonitorPoint[] snapshot;
        lock (gate) snapshot = points.ToArray();

        canvas.SaveState();
        try
        {
            // 背景网格（3 条水平线），不画坐标轴文字：文字交给页面上的 Label，
            // 避免 ICanvas 字体 API 在不同平台上的度量差异。
            canvas.StrokeColor = Color.FromArgb("#1AFFFFFF");
            canvas.StrokeSize = 1;
            for (int i = 1; i <= 3; i++)
            {
                float y = dirtyRect.Top + dirtyRect.Height * i / 4f;
                canvas.DrawLine(dirtyRect.Left, y, dirtyRect.Right, y);
            }

            if (snapshot.Length < 2) return;

            float width = Math.Max(1f, dirtyRect.Width);
            float height = Math.Max(1f, dirtyRect.Height);
            float step = width / (snapshot.Length - 1);
            double ceiling = Ceiling(snapshot);

            PathF path = new();
            bool started = false;
            float x = dirtyRect.Left;
            foreach (MonitorPoint point in snapshot)
            {
                double? value = ValueOf(point);
                if (value is null)
                {
                    started = false;
                    x += step;
                    continue;
                }

                double ratio = Math.Clamp(value.Value / ceiling, 0, 1);
                float y = dirtyRect.Bottom - (float)(ratio * height);
                if (started) path.LineTo(x, y);
                else
                {
                    path.MoveTo(x, y);
                    started = true;
                }
                x += step;
            }

            canvas.StrokeColor = Stroke();
            canvas.StrokeSize = 1.8f;
            canvas.DrawPath(path);
        }
        finally
        {
            canvas.RestoreState();
        }
    }

    private double? ValueOf(MonitorPoint point) => Kind switch
    {
        MonitorTrendKind.Cpu => point.CpuPercent,
        MonitorTrendKind.Memory => point.MemoryPercent,
        MonitorTrendKind.NetworkDown => point.DownBytesPerSecond,
        MonitorTrendKind.NetworkUp => point.UpBytesPerSecond,
        _ => null
    };

    private double Ceiling(MonitorPoint[] snapshot)
    {
        if (Kind is MonitorTrendKind.Cpu or MonitorTrendKind.Memory) return 100;

        // 网络：自适应上限，最低 1 KiB/s，避免全部为 0 时除以 0。
        double max = 1024;
        foreach (MonitorPoint point in snapshot)
        {
            double? value = ValueOf(point);
            if (value is { } number && double.IsFinite(number) && number > max) max = number;
        }
        return max;
    }

    private Color Stroke() => Kind switch
    {
        MonitorTrendKind.Cpu => Color.FromArgb("#4FB3FF"),
        MonitorTrendKind.Memory => Color.FromArgb("#59D9A5"),
        MonitorTrendKind.NetworkDown => Color.FromArgb("#FFB84F"),
        _ => Color.FromArgb("#C792EA")
    };
}
