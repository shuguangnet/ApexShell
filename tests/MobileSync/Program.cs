using ApexShell.Mobile.SyncChecks;

try
{
    await DirectorySyncChecks.RunAsync();
    Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
    return 0;
}
catch (Exception error)
{
    Console.WriteLine(error.Message);
    return 1;
}
