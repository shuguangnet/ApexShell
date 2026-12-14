// tests/MobileTerminal/Program.cs（新增）
try
{
    OutputWindowChecks.Run();
    Utf8FramerChecks.Run();
    HistoryChecks.Run();
    AnsiTrackerChecks.Run();
    await ResizeChecks.RunAsync().ConfigureAwait(false);
    await RecoveryChecks.RunAsync().ConfigureAwait(false);
    await SessionChecks.RunAsync().ConfigureAwait(false);
    await RouteChecks.RunAsync().ConfigureAwait(false);
    await ConcurrencyChecks.RunAsync().ConfigureAwait(false);
    PoolChecks.Run();
    HostKeyChecks.Run();
    KeyEncoderChecks.Run();
    Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine(error.StackTrace);
    return 1;
}
