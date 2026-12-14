// tests/MobileResilience/Program.cs（新增）
try
{
    BackoffChecks.Run();
    ClassifierChecks.Run();
    MemoryChecks.Run();
    await IsolationChecks.RunAsync().ConfigureAwait(false);
    await CoordinatorChecks.RunAsync().ConfigureAwait(false);
    await LifecycleChecks.RunAsync().ConfigureAwait(false);
    Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine(error.StackTrace);
    return 1;
}
