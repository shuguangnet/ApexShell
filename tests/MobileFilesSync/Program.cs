using System;
using System.Threading.Tasks;
using ApexShell.Mobile.FilesSyncChecks;

try
{
    await SyncLoopChecks.RunAsync().ConfigureAwait(false);
    Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
    return 0;
}
catch (Exception error)
{
    Console.WriteLine(error.Message);
    return 1;
}
