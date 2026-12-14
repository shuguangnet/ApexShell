// tests/MobileSecurity/Program.cs（新增）
using ApexShell.Mobile.Security;

internal static class Program
{
    private static async Task<int> Main()
    {
        try
        {
            // 纯同步组
            VaultGuardChecks.Run();
            PathPolicyChecks.Run();

            // 含异步组
            await KeyProtectorChecks.RunAsync();
            await VaultSessionChecks.RunAsync();
            await ArchiveExportChecks.RunAsync();
            await StagingChecks.RunAsync();
            await SshKeyChecks.RunAsync();

            Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            Console.Error.WriteLine(error.StackTrace);
            return 1;
        }
    }
}
