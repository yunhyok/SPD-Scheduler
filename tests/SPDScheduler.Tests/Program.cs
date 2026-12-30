using SPDScheduler.Tests;
using System.Windows.Forms;

Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
var tests = SchedulerTests.All().Concat(IdleGateTests.All()).Concat(ScriptTests.All())
    .Concat(RunnerRecoveryTests.All()).Concat(LogEvidenceTests.All()).Concat(QueueValidationTests.All()).Concat(WorkerTests.All())
    .Concat(ProcessTreeTests.All()).Concat(SettingsMigrationTests.All()).Concat(StatusReaderTests.All()).Concat(BbsPolicyTests.All())
    .Concat(PathConfigurationTests.All()).Concat(ProcessIdentityTests.All()).Concat(ManualResolutionTests.All())
    .Concat(StartupQueueRecoveryTests.All()).Concat(PreprocessingEvidenceTests.All()).Concat(PowerDcQueueTests.All()).Concat(PowerDcWindowsTests.All())
    .Concat(AppLayoutTests.All()).Concat(DiskGateTests.All()).Concat(ResourceThreadTests.All()).Concat(ReliabilityAndUxTests.All()).ToArray();
var failures = 0;
foreach (var (name, test) in tests)
{
    try
    {
        await test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {name}: {exception}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed; {failures} failed.");
return failures == 0 ? 0 : 1;
