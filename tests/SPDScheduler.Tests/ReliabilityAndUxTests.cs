using SPDScheduler.Core;
using SPDScheduler.Windows;

namespace SPDScheduler.Tests;

internal static class ReliabilityAndUxTests
{
    public static IEnumerable<(string Name, Func<Task> Test)> All()
    {
        yield return ("Queued jobs can be reordered safely and preserve FIFO execution order", ReorderQueuedJobs);
        yield return ("Queue reorder blocks during launch preflight and rolls back on save failure", ReorderGuardsAndRollback);
        yield return ("Retry rejects duplicating an active or queued SPD and tool", RetryDuplicateGuard);
        yield return ("Queue mutations roll back in-memory state when persistence fails", MutationRollbacks);
        yield return ("Mixed SPD batches roll back on save failure and retry without phantom duplicates", BatchAddRollback);
        yield return ("Interrupting final observation cannot reuse a late all-clear or launch twice", InterruptedPreflight);
        yield return ("Cancellation during executable validation never records a phantom launch", CancelDuringValidation);
        yield return ("Shutdown after a launch still commits the process identity", ShutdownDuringLaunch);
        yield return ("Paused queue clears delayed observation notice after recovery", PausedCheckRecovery);
        yield return ("SPD rule matching succeeds while another process holds a shared read-write handle", SharedReadWriteSpdRule);
        yield return ("InspectAsync handles a missing run directory without crashing", MissingRunDirectorySafety);
        yield return ("Generated Tcl protects control.txt reads so transient locks cannot stop polling", TclControlReadGuard);
    }

    private static async Task ReorderQueuedJobs()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var first = rig.Add("first.spd");
        var completed = rig.Add("completed.spd");
        completed.Status = JobStatus.Completed;
        var second = rig.Add("second.spd");
        var third = rig.Add("third.spd");

        Check.That(!rig.Engine.MoveQueued(first.Id, -1), "First queued job cannot move higher");
        Check.That(!rig.Engine.MoveQueued(third.Id, 1), "Last queued job cannot move lower");
        Check.That(rig.Engine.MoveQueued(third.Id, -1), "Move third above second");
        Check.That(rig.Engine.MoveQueued(third.Id, -1), "Move third above first, skipping completed row");
        Check.Equal(third.Id, rig.Engine.Jobs[0].Id, "Moved job reaches top of queue");
        Check.Equal(first.Id, rig.Engine.Jobs[2].Id, "Previous first job shifts past non-queued row");
        Check.Equal(second.Id, rig.Engine.Jobs[3].Id, "Second job stays after first");

        var reloaded = rig.Store.Load().Jobs.Where(j => j.Status == JobStatus.Queued).Select(j => j.Id).ToArray();
        Check.That(reloaded.SequenceEqual([third.Id, first.Id, second.Id]), "Reordered queue persists across reload");

        rig.Engine.Start();
        await rig.TickAsync();
        Check.Equal(third.Id, rig.Runner.Launched.Single(), "Execution follows the updated FIFO order");

        Check.Throws<InvalidOperationException>(() => rig.Engine.MoveQueued(completed.Id, -1), "Non-queued jobs cannot be reordered");
    }

    private static async Task ReorderGuardsAndRollback()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var first = rig.Add("first.spd");
        var second = rig.Add("second.spd");
        long firstOrder = first.Order;
        long secondOrder = second.Order;

        using (File.Open(rig.Store.QueuePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Check.Throws<IOException>(() => rig.Engine.MoveQueued(second.Id, -1), "Report failed reorder persistence");
        Check.That(rig.Engine.Jobs.Select(j => j.Id).SequenceEqual([first.Id, second.Id]), "Rollback list order on save failure");
        Check.Equal(firstOrder, first.Order, "Rollback first order on save failure");
        Check.Equal(secondOrder, second.Order, "Rollback second order on save failure");

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Probe.BeforeCaptureAsync = capture =>
        {
            if (capture != 2) return Task.CompletedTask;
            reached.SetResult();
            return release.Task;
        };
        rig.Engine.Start();
        var tick = rig.Engine.TickAsync();
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check.Throws<InvalidOperationException>(() => rig.Engine.MoveQueued(second.Id, -1), "Reject reorder while launch preflight owns the queue");
        }
        finally { release.TrySetResult(); await tick; }
    }

    private static async Task RetryDuplicateGuard()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var failed = rig.Add("dup.spd");
        failed.Status = JobStatus.Failed;
        failed.LastError = "Synthetic failure";
        rig.Engine.Save();
        Check.Equal(0, rig.Engine.AddFiles([failed.FilePath]).Count, "Re-adding a failed SPD should succeed");
        var queued = rig.Engine.Jobs.Single(j => j.Status == JobStatus.Queued);
        Check.Throws<InvalidOperationException>(() => rig.Engine.Retry(failed.Id), "Retry must reject duplicating an already queued SPD and tool");
        Check.Equal(JobStatus.Failed, failed.Status, "Rejected retry keeps failed job unchanged");
        rig.Engine.SetTool(queued.Id, SimulationTool.PowerDC);
        rig.Engine.Retry(failed.Id);
        Check.Equal(JobStatus.Queued, failed.Status, "Retry succeeds when the other queued entry targets a different tool");
    }

    private static async Task MutationRollbacks()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var queued = rig.Add("queued.spd");
        var failed = rig.Add("failed.spd");
        failed.Status = JobStatus.Failed;
        failed.LastError = "Previous error";
        failed.FinishedAt = rig.Clock.Now;
        rig.Engine.Save();

        using (File.Open(rig.Store.QueuePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check.Throws<IOException>(() => rig.Engine.SetSchedule(queued.Id, rig.Clock.Now.AddHours(1)), "Schedule save failure throws");
            Check.That(queued.ScheduledAt is null && queued.ScheduleTimeZone is null, "Schedule rolls back");

            Check.Throws<IOException>(() => rig.Engine.Remove(queued.Id), "Remove save failure throws");
            Check.That(rig.Engine.Jobs.Contains(queued), "Remove rolls back");

            Check.Throws<IOException>(() => rig.Engine.Retry(failed.Id), "Retry save failure throws");
            Check.That(failed.Status == JobStatus.Failed && failed.LastError == "Previous error" && failed.FinishedAt == rig.Clock.Now, "Retry rolls back");

            Check.Throws<IOException>(() => rig.Engine.Skip(failed.Id), "Skip save failure throws");
            Check.Equal("Previous error", failed.LastError, "Skip rolls back");

            var updated = new AppSettings { IdleSeconds = 120 };
            Check.Throws<IOException>(() => rig.Engine.UpdateSettings(updated), "UpdateSettings save failure throws");
            Check.Equal(60, rig.Engine.Settings.IdleSeconds, "UpdateSettings rolls back");
        }
    }

    private static async Task BatchAddRollback()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var existing = rig.Add("기존.SPD");
        rig.Engine.Start();
        string a = rig.CreateFile("first.spd"), b = rig.CreateFile("두 번째.SPD");
        string[] files = [a, existing.FilePath, b, a.ToUpperInvariant(), rig.CreateFile("wrong.txt")];
        using (File.Open(rig.Store.QueuePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check.Equal(1, rig.Engine.AddFiles([existing.FilePath]).Count, "All-rejected input must not write");
            Check.Throws<IOException>(() => rig.Engine.AddFiles(files), "A locked queue must report the failed save");
            Check.That(!rig.Engine.IsArmed && rig.Engine.StatusText.Contains("저장 실패"), "Report the failure and pause");
            Check.Equal(existing.Id, rig.Engine.Jobs.Single().Id, "Unsaved additions must be removed from memory");
        }
        Check.Equal(existing.Id, rig.Store.Load().Jobs.Single().Id, "Keep the last good queue on disk");
        Check.Equal(3, rig.Engine.AddFiles(files).Count, "Reject only duplicates and the wrong extension on retry");
        Check.That(!rig.Engine.IsArmed && rig.Engine.StatusText.Contains("저장 완료"),
            "Confirm the durable retry without resuming automatic launches");
        var restored = rig.Store.Load().Jobs;
        Check.That(restored.Select(j => j.FilePath).SequenceEqual([existing.FilePath, a, b]), "Restore the exact accepted order");
        Check.That(restored.Select(j => j.Order).SequenceEqual([0L, 1L, 2L]), "Failed adds do not consume order numbers");
    }

    private static async Task InterruptedPreflight()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var job = rig.Add("interrupted.spd");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        rig.Probe.BeforeCaptureAsync = capture =>
        {
            calls = capture;
            if (capture != 2) return Task.CompletedTask;
            entered.SetResult();
            return release.Task;
        };
        rig.Engine.Start();
        using var cancel = new CancellationTokenSource();
        var tick = rig.Engine.TickAsync(interruptObservation: cancel.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await tick.WaitAsync(TimeSpan.FromSeconds(2));
            rig.Add("next.spd");
            await rig.TickAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Check.Equal(2, calls, "Do not pile up new probes behind a stalled one");
            Check.That(rig.Engine.IsArmed && job.Run is null && rig.Runner.Launched.Count == 0, "Keep launch pending");
        }
        finally { release.TrySetResult(); }
        long deadline = Environment.TickCount64 + 5000;
        while (rig.Runner.Launched.Count == 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await rig.TickAsync();
        }
        Check.That(calls >= 4, "Require both a fresh observation and a fresh confirmation");
        Check.Equal(job.Id, rig.Runner.Launched.Single(), "Resume FIFO exactly once");
    }

    private static async Task CancelDuringValidation()
    {
        foreach (bool exiting in new[] { false, true })
        {
            using var rig = new TestRig();
            await rig.InitializeAsync();
            var job = rig.Add("preflight.spd");
            rig.Engine.Start();
            using var cancel = new CancellationTokenSource();
            rig.Runner.BeforeValidateConfiguration = _ => cancel.Cancel();
            if (exiting) await rig.Engine.TickAsync(cancel.Token);
            else await rig.Engine.TickAsync(interruptObservation: cancel.Token);
            Check.That(job.Run is null && job.Status == JobStatus.Queued && rig.Runner.Launched.Count == 0,
                "User input during validation must prevent a new launch");
            Check.That(rig.Store.Load().Jobs.Single().Run is null, "Restart must not see an unbound launch");
        }
    }

    private static async Task ShutdownDuringLaunch()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var job = rig.Add("launching.spd");
        rig.Engine.Start();
        using var stopping = new CancellationTokenSource();
        rig.Runner.BeforeLaunch = _ => stopping.Cancel();
        await rig.Engine.TickAsync(stopping.Token);
        var saved = rig.Store.Load().Jobs.Single();
        Check.Equal(job.Id, rig.Runner.Launched.Single(), "Exactly one simulated launch");
        Check.Equal(rig.Probe.Processes.Single().Identity, saved.Run?.Process, "Save the PID before releasing the command");
    }

    private static async Task PausedCheckRecovery()
    {
        using var rig = new TestRig();
        await rig.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Probe.BeforeCaptureAsync = _ => { entered.TrySetResult(); return release.Task; };
        using var cancel = new CancellationTokenSource();
        var check = rig.Engine.TickAsync(interruptObservation: cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await check.WaitAsync(TimeSpan.FromSeconds(2));
        await rig.TickAsync();
        Check.That(rig.Engine.StatusText.Contains("조회 지연"), "An unfinished read must be visible");
        release.SetResult();
        long deadline = Environment.TickCount64 + 5000;
        while (rig.Engine.StatusText.Contains("조회 지연") && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
            await rig.TickAsync();
        }
        Check.That(!rig.Engine.IsArmed && rig.Engine.StatusText.Contains("상태 확인 완료"), "Clear the notice without arming");
    }

    private static async Task SharedReadWriteSpdRule()
    {
        using var rig = new TestRig();
        string spd = rig.CreateFile("locked.spd");
        File.WriteAllText(spd, "Header\nWorkflow=ExtractionMode\nFooter\n");
        var rule = new CompletionRule { Tool = SimulationTool.PowerSI, Workflow = "Extraction", SpdPattern = "Workflow=ExtractionMode", StartedPattern = "START", CompletedPattern = "DONE" };
        using var simulatedPowerSiHandle = new FileStream(spd, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var findRule = typeof(PowerSiRunner).GetMethod("FindRuleAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var matched = await (Task<CompletionRule?>)findRule.Invoke(null, [spd, (IEnumerable<CompletionRule>)[rule], CancellationToken.None])!;
        Check.That(matched is not null && matched.Workflow == "Extraction", "Rule lookup must succeed even while PowerSI/PowerDC holds a read-write handle");
    }

    private static async Task MissingRunDirectorySafety()
    {
        using var rig = new TestRig();
        string missingDir = Path.Combine(rig.DirectoryPath, "missing-run-dir");
        var job = new JobItem
        {
            FilePath = rig.CreateFile("missing-dir.spd"),
            Status = JobStatus.Running,
            Run = new RunRecord
            {
                DirectoryPath = missingDir,
                CreatedAt = rig.Clock.Now,
                Process = new ProcessIdentity(int.MaxValue, rig.Clock.Now, @"C:\SyntheticOnly\PowerSI.exe")
            }
        };
        var runner = (PowerSiRunner)Activator.CreateInstance(typeof(PowerSiRunner),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, [(Func<ProcessIdentity, (bool, bool, string?)>)(_ => (true, true, null)),
                (Func<ProcessIdentity, CancellationToken, Task<string?>>)((_, _) => Task.FromResult<string?>(null))], null)!;
        var observation = await runner.InspectAsync(job, new AppSettings(), new ProcessSnapshot(rig.Clock.Now, []), CancellationToken.None);
        Check.Equal(RunStage.Starting, observation.Stage, "Missing run directory must not crash inspection with DirectoryNotFoundException");
    }

    private static Task TclControlReadGuard()
    {
        string script = PowerSiRunner.CreateScript(Guid.NewGuid(), "synthetic.spd", "synthetic-run");
        int poll = script.IndexOf("proc scheduler_poll", StringComparison.Ordinal);
        int readCatch = script.IndexOf("if {[catch {", poll, StringComparison.Ordinal);
        int closeGuard = script.IndexOf("if {$f ne \"\"} {catch {close $f}}", poll, StringComparison.Ordinal);
        int reschedule = script.IndexOf("after 500 scheduler_poll", poll, StringComparison.Ordinal);
        Check.That(poll >= 0 && readCatch > poll && closeGuard > readCatch && reschedule > closeGuard,
            "scheduler_poll must catch transient control.txt open/read locks and continue polling");
        return Task.CompletedTask;
    }
}
