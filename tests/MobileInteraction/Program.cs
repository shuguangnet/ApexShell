// tests/MobileInteraction/Program.cs（新增）
try
{
    ModifierLockChecks.Run();
    KeyBindingChecks.Run();
    FontScaleChecks.Run();
    SoftKeyboardChecks.Run();
    TabChecks.Run();
    await ViewPoolChecks.RunAsync().ConfigureAwait(false);
    await UiCommandChecks.RunAsync().ConfigureAwait(false);
    Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine(error.StackTrace);
    return 1;
}
