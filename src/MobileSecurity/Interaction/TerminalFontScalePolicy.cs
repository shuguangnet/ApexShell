// src/MobileSecurity/Interaction/TerminalFontScalePolicy.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>
/// 设置持久化的最小抽象。`src/MobileSecurity` 是 `net10.0`（无 MAUI），因此不能在引擎层直接写
/// <c>Microsoft.Maui.Storage.Preferences</c>；MAUI 层用 <c>Preferences.Default</c> 实现本接口
/// （<c>src/Mobile/Platform/Terminal/MauiPreferenceStore.cs</c>）。
/// </summary>
public interface ITerminalPreferenceStore
{
    double ReadFontSize(double fallback);
    void WriteFontSize(double size);
}

/// <summary>
/// 字号策略。上限/下限取自 T5 §2.4 的"12–20（默认 14）"，步进 0.5。
/// <para>
/// **pinch 的语义**：<see cref="TryPinch"/> 的参数是 <c>PinchGestureUpdatedEventArgs.Scale</c>，
/// 即"相对上一次事件的增量比例"（不是绝对字号）。本类把它累乘到当前值并量化到 0.5。
/// </para>
/// </summary>
public sealed class TerminalFontScalePolicy
{
    public const double MinSize = 12;
    public const double MaxSize = 20;
    public const double DefaultSize = 14;
    public const double StepSize = 0.5;

    /// <summary>手指抬起后等待多久才提交（毫秒）。与 T5 的 resize 防抖同量级，互不叠加。</summary>
    public const long SettleDelayMs = 150;

    private const double Epsilon = 1e-6;

    private readonly ITerminalPreferenceStore store;
    private double current;
    private double pending;
    private long pendingAt;
    private bool pendingWrite;

    public TerminalFontScalePolicy(ITerminalPreferenceStore store)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        current = Clamp(store.ReadFontSize(DefaultSize));
        pending = current;
        pendingAt = long.MinValue;
    }

    /// <summary>已生效的字号（页面上正在用的）。</summary>
    public double Size => current;

    /// <summary>是否有尚未提交的捏合结果。</summary>
    public bool HasPending => pendingWrite;

    /// <summary>量化 + 夹取。非有限值一律回落到默认值（防止 NaN 传播到 JSON）。</summary>
    public static double Clamp(double size)
    {
        if (!double.IsFinite(size)) return DefaultSize;
        double quantized = Math.Round(size / StepSize, MidpointRounding.AwayFromZero) * StepSize;
        return Math.Clamp(quantized, MinSize, MaxSize);
    }

    /// <summary>
    /// 处理一帧捏合。返回是否跨过了一个 0.5 步进（调用方据此决定要不要立刻预览/震动）。
    /// <paramref name="size"/> 输出"量化后的目标字号"（即使返回 false 也给出当前目标，便于 UI 显示）。
    /// </summary>
    public bool TryPinch(double relativeScale, long now, out double size)
    {
        double source = pendingWrite ? pending : current;
        size = source;
        if (!double.IsFinite(relativeScale) || relativeScale <= 0) return false;
        double target = Clamp(source * relativeScale);
        size = target;
        if (Math.Abs(target - source) < StepSize - Epsilon) return false;   // 未跨步：忽略
        if (pendingWrite && Math.Abs(target - pending) < Epsilon) return false;
        pending = target;
        pendingAt = now;
        pendingWrite = true;
        return true;
    }

    /// <summary>手指抬起/静默结束：若已静默 <see cref="SettleDelayMs"/>，提交并持久化。</summary>
    public bool TrySettle(long now, out double size)
    {
        size = current;
        if (!pendingWrite) return false;
        if (now - pendingAt < SettleDelayMs) return false;
        pendingWrite = false;
        if (Math.Abs(pending - current) < Epsilon) return false;
        current = pending;
        size = current;
        store.WriteFontSize(current);
        return true;
    }

    /// <summary>设置面板/重置按钮：立即生效并持久化。返回是否真的变化。</summary>
    public bool TrySet(double size, out double applied)
    {
        double target = Clamp(size);
        applied = current;
        if (Math.Abs(target - current) < Epsilon)
        {
            pendingWrite = false;
            pending = current;
            return false;
        }
        current = target;
        pending = target;
        pendingWrite = false;
        applied = current;
        store.WriteFontSize(current);
        return true;
    }

    /// <summary>未提交的目标字号（UI 显示"14.5"这类预览值；不改变 <see cref="Size"/>）。</summary>
    public double PeekPending() => pendingWrite ? pending : current;

    /// <summary>丢弃未提交的捏合（标签切换/页面销毁）。</summary>
    public void Cancel()
    {
        pendingWrite = false;
        pending = current;
    }
}
