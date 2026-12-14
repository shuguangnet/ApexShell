// tests/MobileWorkspace/Program.cs（新增）
try
{
    ConnectionCrudChecks.Run();
    LosslessChecks.Run();
    TrashChecks.Run();
    RestoreChecks.Run();
    Console.WriteLine($"ALL PASS ({Harness.Checks} checks)");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine(error.StackTrace);
    return 1;
}
