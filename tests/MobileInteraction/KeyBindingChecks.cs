// tests/MobileInteraction/KeyBindingChecks.cs（新增）
using ApexShell.Mobile.Security;

internal static class KeyBindingChecks
{
    internal static void Run()
    {
        EditingKeys();
        CursorKeysFollowDecckm();
        FunctionKeys();
        Symbols();
        LettersWithModifiers();
        ModifierIgnoredCases();
        ConsumeAfterSequence();
        LockedModifierPersists();
        Harness.Pass("KeyBinding: editing / DECCKM / F1-F12 / symbols / letters / ignored / consume / locked");
    }

    private static TerminalKeyBindingEngine Engine(Func<bool>? cursorKeys = null) =>
        new(new TerminalKeyEncoder(), cursorKeys);

    private static TerminalKeyButton Button(string id) =>
        TerminalKeyCatalog.Find(id) ?? throw new InvalidOperationException("缺少按钮：" + id);

    private static void EditingKeys()
    {
        TerminalKeyBindingEngine engine = Engine();
        Harness.Equal("\u001b", engine.Press(Button("escape"), 0).Sequence, "Esc");
        Harness.Equal("\t", engine.Press(Button("tab"), 0).Sequence, "Tab");
        Harness.Equal("\u001b[Z", engine.Press(Button("backtab"), 0).Sequence, "Shift+Tab");
        Harness.Equal("\u001b[5~", engine.Press(Button("pgup"), 0).Sequence, "PgUp");
        Harness.Equal("\u001b[6~", engine.Press(Button("pgdn"), 0).Sequence, "PgDn");
        Harness.Equal("\u001b[3~", engine.Press(Button("delete"), 0).Sequence, "Del");
        Harness.Equal("\u007f", engine.Press(Button("backspace"), 0).Sequence, "Backspace");
        Harness.Equal("\r", engine.Press(Button("enter"), 0).Sequence, "Enter");
    }

    private static void CursorKeysFollowDecckm()
    {
        bool application = false;
        TerminalKeyBindingEngine engine = Engine(() => application);
        Harness.Equal("\u001b[A", engine.Press(Button("up"), 0).Sequence, "普通模式 ↑ 是 CSI");
        Harness.Equal("\u001b[H", engine.Press(Button("home"), 0).Sequence, "普通模式 Home 是 CSI");

        application = true;   // 模拟 vim/less 打开 ?1h
        Harness.Equal("\u001bOA", engine.Press(Button("up"), 0).Sequence, "DECCKM 后 ↑ 立刻变 SS3");
        Harness.Equal("\u001bOD", engine.Press(Button("left"), 0).Sequence, "DECCKM 后 ← 是 SS3");
        Harness.Equal("\u001bOF", engine.Press(Button("end"), 0).Sequence, "DECCKM 后 End 是 SS3");
        Harness.Check(engine.ApplicationCursorKeys, "编码器状态已同步");

        application = false;
        Harness.Equal("\u001b[C", engine.Press(Button("right"), 0).Sequence, "退回普通模式后 → 是 CSI");
    }

    private static void FunctionKeys()
    {
        TerminalKeyBindingEngine engine = Engine();
        Harness.Equal("\u001bOP", engine.Press(Button("f1"), 0).Sequence, "F1");
        Harness.Equal("\u001bOS", engine.Press(Button("f4"), 0).Sequence, "F4");
        Harness.Equal("\u001b[15~", engine.Press(Button("f5"), 0).Sequence, "F5");
        Harness.Equal("\u001b[24~", engine.Press(Button("f12"), 0).Sequence, "F12");
        Harness.Equal(TerminalKeyId.F12, TerminalKeyCatalog.FunctionRow[11].Key, "F12 的枚举值连续");
    }

    private static void Symbols()
    {
        TerminalKeyBindingEngine engine = Engine();
        Harness.Equal("/", engine.Press(Button("slash"), 0).Sequence, "斜杠");
        Harness.Equal("-", engine.Press(Button("dash"), 0).Sequence, "连字符");
        Harness.Equal("|", engine.Press(Button("pipe"), 0).Sequence, "竖线");
        Harness.Equal("~", engine.Press(Button("tilde"), 0).Sequence, "波浪号");
        Harness.Equal(" ", engine.Press(Button("space"), 0).Sequence, "空格");
    }

    private static void LettersWithModifiers()
    {
        TerminalKeyBindingEngine engine = Engine();
        Harness.Equal("c", engine.Press(Button("letter-c"), 0).Sequence, "无修饰 → 字面 c");

        engine.Press(Button("ctrl"), 10);                       // Once
        Harness.Equal("\u0003", engine.Press(Button("letter-c"), 20).Sequence, "Ctrl+C → 0x03");
        Harness.Equal(ModifierCombo.None, engine.Modifiers.Combo, "Once 已被消费");

        engine.Press(Button("alt"), 30);
        Harness.Equal("\u001bx", engine.Press(Button("letter-x"), 40).Sequence, "Alt+x → ESC 前缀");

        engine.Press(Button("ctrl"), 50);
        engine.Press(Button("alt"), 60);
        Harness.Equal("\u0001", engine.Press(Button("letter-a"), 70).Sequence, "Ctrl+Alt+a → 只取 Ctrl");
    }

    private static void ModifierIgnoredCases()
    {
        TerminalKeyBindingEngine engine = Engine();
        engine.Press(Button("ctrl"), 0);
        TerminalKeyPress withCtrl = engine.Press(Button("slash"), 10);
        Harness.Equal("/", withCtrl.Sequence, "Ctrl+/ 仍发字面斜杠");
        Harness.Check(withCtrl.ModifierIgnored, "并标记修饰键被忽略");

        engine.Press(Button("alt"), 20);
        TerminalKeyPress withAlt = engine.Press(Button("up"), 30);
        Harness.Equal("\u001b[A", withAlt.Sequence, "Alt+↑ 不发 ESC 前缀");
        Harness.Check(withAlt.ModifierIgnored, "并标记 Alt 被忽略");

        engine.Press(Button("alt"), 40);
        Harness.Equal("\u001b\r", engine.Press(Button("enter"), 50).Sequence, "Alt+Enter 有 ESC 前缀");
    }

    private static void ConsumeAfterSequence()
    {
        TerminalKeyBindingEngine engine = Engine();
        engine.Press(Button("ctrl"), 0);
        engine.Press(Button("letter-d"), 10);
        Harness.Equal(ModifierCombo.None, engine.Modifiers.Combo, "发送后组合清空");
        Harness.Equal("d", engine.Press(Button("letter-d"), 20).Sequence, "下一次是字面 d");
    }

    private static void LockedModifierPersists()
    {
        TerminalKeyBindingEngine engine = Engine();
        engine.Press(Button("ctrl"), 0);
        engine.Press(Button("ctrl"), 100);                       // Locked
        Harness.Equal("\u0003", engine.Press(Button("letter-c"), 200).Sequence, "第一次 Ctrl+C");
        Harness.Equal("\u0004", engine.Press(Button("letter-d"), 300).Sequence, "第二次 Ctrl+D（锁定持续）");
        Harness.Equal(ModifierLockMode.Locked, engine.Modifiers.Ctrl, "仍然是 Locked");
    }
}
