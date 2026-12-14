// src/MobileSecurity/Interaction/ModifierLockState.cs（新增）
namespace ApexShell.Mobile.Security;

/// <summary>可粘滞的修饰键。索引 0/1 直接用于内部数组，顺序不可改。</summary>
public enum TerminalModifier { Ctrl = 0, Alt = 1 }

/// <summary>粘滞修饰键的三态。</summary>
public enum ModifierLockMode { Off = 0, Once = 1, Locked = 2 }

/// <summary>一次按键时的修饰键组合（纯数据，便于断言的输出）。</summary>
public readonly record struct ModifierCombo(bool Ctrl, bool Alt)
{
    public bool Any => Ctrl || Alt;
    public static ModifierCombo None => default;
    public override string ToString() => Ctrl && Alt ? "Ctrl+Alt" : Ctrl ? "Ctrl" : Alt ? "Alt" : "None";
}

/// <summary>
/// 粘滞 Ctrl / Alt 的纯状态机。**不持有 UI、不持有定时器**：时间由调用方以毫秒传入，
/// 因此可以在 `net10.0` 测试里精确断言"420ms 双击 / 8s 自动复位"。
/// <para>
/// 与桌面的一致性：桌面把"双击 Ctrl"解释为"打开命令栏"（<c>terminal.js:164-171</c> 的 420ms），
/// 移动端没有物理 Ctrl，双击粘滞按钮表达的是"锁定"，所以**不复用**那个动作；
/// 但窗口常量取同一个 420ms，保持肌肉记忆一致。
/// </para>
/// </summary>
public sealed class ModifierLockState
{
    /// <summary>双击判定窗口（与 <c>terminal.js:166</c> 的 420ms 同值）。</summary>
    public const long DoubleTapWindowMs = 420;

    /// <summary>Once 模式的自动复位时间（无后续按键时）。</summary>
    public const long AutoResetMs = 8000;

    private readonly ModifierLockMode[] modes = new ModifierLockMode[2];
    private readonly long[] armedAt = new long[2];
    // -1 = 从未点过（哨兵）。若用 0 作初始值，`Tap(now=20)` 会被误判成"20ms 前刚点过"→ 直接 Locked。
    private readonly long[] lastTap = [-1, -1];

    public ModifierLockMode Ctrl => modes[(int)TerminalModifier.Ctrl];
    public ModifierLockMode Alt => modes[(int)TerminalModifier.Alt];

    public ModifierCombo Combo => new(Ctrl != ModifierLockMode.Off, Alt != ModifierLockMode.Off);

    public ModifierLockMode ModeOf(TerminalModifier modifier) => modes[(int)modifier];

    /// <summary>点按一次修饰键，返回点按后的模式。</summary>
    public ModifierLockMode Tap(TerminalModifier modifier, long now)
    {
        int index = (int)modifier;
        bool doubleTap = lastTap[index] >= 0 && now - lastTap[index] <= DoubleTapWindowMs;
        switch (modes[index])
        {
            case ModifierLockMode.Off:
                // 上一次点按在窗口内 → 直接进入持续锁定（"双击"）。
                modes[index] = doubleTap ? ModifierLockMode.Locked : ModifierLockMode.Once;
                armedAt[index] = now;
                break;
            case ModifierLockMode.Once:
                // 窗口内是"双击"→ 锁定；窗口外是"取消"→ 关闭。
                modes[index] = doubleTap ? ModifierLockMode.Locked : ModifierLockMode.Off;
                if (modes[index] == ModifierLockMode.Off) armedAt[index] = 0;
                break;
            default:
                modes[index] = ModifierLockMode.Off;
                armedAt[index] = 0;
                break;
        }
        lastTap[index] = now;
        return modes[index];
    }

    /// <summary>一次键序列发送后调用：只复位 Once，Locked 保持（这是"锁定连发"的基础）。</summary>
    public bool Consume()
    {
        bool changed = false;
        for (int index = 0; index < modes.Length; index++)
        {
            if (modes[index] != ModifierLockMode.Once) continue;
            modes[index] = ModifierLockMode.Off;
            armedAt[index] = 0;
            changed = true;
        }
        return changed;
    }

    /// <summary>周期滴答（UI 每 500ms 调一次）：Once 超时自动复位。返回是否发生变化。</summary>
    public bool Tick(long now)
    {
        bool changed = false;
        for (int index = 0; index < modes.Length; index++)
        {
            if (modes[index] != ModifierLockMode.Once) continue;
            if (now - armedAt[index] < AutoResetMs) continue;
            modes[index] = ModifierLockMode.Off;
            armedAt[index] = 0;
            changed = true;
        }
        return changed;
    }

    public void Reset()
    {
        Array.Clear(modes);
        Array.Clear(armedAt);
        Array.Fill(lastTap, -1);
    }
}
