using System;
using System.Threading.Tasks;
using ApexShell.Mobile.FilesChecks;

try
{
    SupportChecks.Run();
    JanitorChecks.Run();
    await DirectoryNavigatorChecks.RunAsync().ConfigureAwait(false);
    await TransferQueueChecks.RunAsync().ConfigureAwait(false);
    await TextAndOpsChecks.RunAsync().ConfigureAwait(false);
    Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
    return 0;
}
catch (Exception error)
{
    Console.WriteLine(error.Message);
    return 1;
}
