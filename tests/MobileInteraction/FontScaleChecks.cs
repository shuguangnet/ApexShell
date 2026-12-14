// tests/MobileInteraction/FontScaleChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class FontScaleChecks
{
    internal static void Run()
    {
        DefaultsFromStore();
        ClampsToRange();
        IgnoresSubStep();
        AccumulatesAcrossFrames();
        SettleCommitsOnce();
        SetImmediatePersists();
        PersistsAcrossInstances();
        CancelDiscardsPending();
        Harness.Pass("FontScale: default / clamp / sub-step / accumulate / settle / set / persist / cancel");
    }

    private static void DefaultsFromStore()
    {
        var store = new FakePreferenceStore();
        var policy = new TerminalFontScalePolicy(store);
        Harness.Equal(TerminalFontScalePolicy.DefaultSize, policy.Size, "空存储 → 默认 14");
        Harness.Check(!policy.HasPending, "初始无 pending");
    }

    private static void ClampsToRange()
    {
        Harness.Equal(12.0, TerminalFontScalePolicy.Clamp(0), "低于下限夹到 12");
        Harness.Equal(20.0, TerminalFontScalePolicy.Clamp(100), "高于上限夹到 20");
        Harness.Equal(14.0, TerminalFontScalePolicy.Clamp(double.NaN), "NaN → 默认值");
        Harness.Equal(14.5, TerminalFontScalePolicy.Clamp(14.3), "量化到 0.5 步进");
        Harness.Equal(14.0, TerminalFontScalePolicy.Clamp(14.2), "14.2 量化到 14.0");
    }

    private static void IgnoresSubStep()
    {
        var policy = new TerminalFontScalePolicy(new FakePreferenceStore());
        Harness.Check(!policy.TryPinch(1.005, 0, out _), "0.5% 的捏合不跨步");
        Harness.Check(!policy.HasPending, "未跨步不产生 pending");
    }

    private static void AccumulatesAcrossFrames()
    {
        var policy = new TerminalFontScalePolicy(new FakePreferenceStore());
        Harness.Check(policy.TryPinch(1.04, 0, out double first), "1.04 → 跨一步");
        Harness.Equal(14.5, first, "目标 14.5");
        Harness.Check(policy.TryPinch(1.04, 16, out double second), "下一帧继续累乘");
        Harness.Equal(15.0, second, "目标 15.0（基于 pending 而不是 current）");
        Harness.Equal(14.0, policy.Size, "未提交前 Size 仍是 14");
        Harness.Equal(15.0, policy.PeekPending(), "PeekPending 显示 15.0");
    }

    private static void SettleCommitsOnce()
    {
        var store = new FakePreferenceStore();
        var policy = new TerminalFontScalePolicy(store);
        policy.TryPinch(1.04, 0, out _);
        Harness.Check(!policy.TrySettle(100, out _), "未到 150ms 不提交");
        Harness.Check(policy.TrySettle(150, out double size), "到 150ms 提交");
        Harness.Equal(14.5, size, "提交后的字号");
        Harness.Equal(14.5, policy.Size, "Size 已更新");
        Harness.Equal(1, store.Writes, "持久化一次");
        Harness.Check(!policy.TrySettle(1000, out _), "重复提交返回 false");
    }

    private static void SetImmediatePersists()
    {
        var store = new FakePreferenceStore();
        var policy = new TerminalFontScalePolicy(store);
        Harness.Check(policy.TrySet(16.5, out double applied), "设置 16.5 生效");
        Harness.Equal(16.5, applied, "返回应用值");
        Harness.Equal(16.5, store.Stored, "立即写存储");
        Harness.Check(!policy.TrySet(16.5, out _), "同值返回 false");
    }

    private static void PersistsAcrossInstances()
    {
        var store = new FakePreferenceStore { Stored = 18 };
        var policy = new TerminalFontScalePolicy(store);
        Harness.Equal(18.0, policy.Size, "新实例读回 18");
        Harness.Check(policy.TrySet(20.0, out _), "改成上限");
        Harness.Equal(20.0, new TerminalFontScalePolicy(store).Size, "再次读回 20");
        Harness.Equal(20.0, TerminalFontScalePolicy.Clamp(20.4), "越界值量化/夹取到 20");
    }

    private static void CancelDiscardsPending()
    {
        var policy = new TerminalFontScalePolicy(new FakePreferenceStore());
        policy.TryPinch(1.2, 0, out _);
        Harness.Check(policy.HasPending, "有 pending");
        policy.Cancel();
        Harness.Check(!policy.HasPending, "Cancel 后无 pending");
        Harness.Check(!policy.TrySettle(1000, out _), "Cancel 后不再提交");
        Harness.Equal(14.0, policy.Size, "字号未变");
    }
}
