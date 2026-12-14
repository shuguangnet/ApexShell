namespace ApexShell.Mobile.MonitorChecks;

internal static class Runner
{
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            switch (args)
            {
                case []:
                    MetricsChecks.Run();
                    await RingAndPolicyChecks.RunAsync().ConfigureAwait(false);
                    ProcessChecks.Run();
                    ParseChecks.Run();
                    await EngineChecks.RunAsync().ConfigureAwait(false);
                    break;
                case ["metrics"]:
                    MetricsChecks.Run();
                    break;
                case ["ring"]:
                    await RingAndPolicyChecks.RunAsync().ConfigureAwait(false);
                    break;
                case ["process"]:
                    ProcessChecks.Run();
                    break;
                case ["parse"]:
                    ParseChecks.Run();
                    break;
                case ["engine"]:
                    await EngineChecks.RunAsync().ConfigureAwait(false);
                    break;
                default:
                    Console.Error.WriteLine("用法: dotnet run -- [metrics|ring|process|parse|engine]");
                    return 2;
            }

            Console.WriteLine($"PASS 全部 {Harness.Checks} 项检查");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
