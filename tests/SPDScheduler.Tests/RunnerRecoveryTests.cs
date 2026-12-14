using SPDScheduler.Core;
using SPDScheduler.Windows;

namespace SPDScheduler.Tests;

internal static class RunnerRecoveryTests
{
    public static IEnumerable<(string Name, Func<Task> Test)> All()
    {
        yield return ("Saved marker plus readable exited identities confirms success", SavedAndGone);
        yield return ("Exit without a verified empty Tcl error holds completion", ExitFailed);
        yield return ("Legacy blank exit waits for the right GUI and solver across restart and disk recovery", LegacyExitRecovery);
        yield return ("PowerSI 25.1 blank exit remains armed without repeating save", PendingExit);
        yield return ("Script PID mismatch blocks save, exit and cleanup", ScriptOwnership);
        yield return ("The Tcl and Windows PIDs must stay verified through the last status read", LateOwnershipChange);
        yield return ("Stale GUI and live solver cannot save after the root disappears", MissingRoot);
        yield return ("A changed completion signal does not permanently pause the queue", ChangedAtSave);
        yield return ("Saved marker cannot bypass incomplete process inventory", SavedWithIncompleteInventory);
        yield return ("Saved marker cannot bypass a known live descendant", SavedWithDescendant);
        yield return ("Another run's saved marker is never success", ForeignSavedMarker);
        yield return ("Persisted save intent without delivered control is not Saving", UndeliveredSaveIntent);
        yield return ("Delivered save token is idempotent during recovery", IdempotentSaveToken);
        yield return ("Unreadable child preserves fresh GUI start and completion across restart", ChildIdentityRecovery);
        yield return ("Unreadable root defers observation without authorizing stale GUI completion", RootIdentityRecovery);
        yield return ("Saved run waits for an unreadable child identity to resolve", SavedWithUnreadableChild);
        yield return ("Transient identity failure immediately before save keeps the queue armed", SaveIdentityRecovery);
        yield return ("Exited children are retired before inaccessible PID reuse can block completion", RetiredChildCompletion);
        yield return ("Persisted children with proven PID replacements cannot block cleanup", ReusedChildCleanup);
        yield return ("Live orphaned children survive reconciliation after restart", LiveOrphanRecovery);
    }

    private static JobItem Job(TestRig rig)
    {
        var directory = Path.Combine(rig.DirectoryPath, "run");
        Directory.CreateDirectory(directory);
        return new JobItem { FilePath = rig.CreateFile("synthetic.spd"), Status = JobStatus.Running,
            Run = new RunRecord { DirectoryPath = directory, CreatedAt = rig.Clock.Now,
                Process = new ProcessIdentity(int.MaxValue, rig.Clock.Now, @"C:\SyntheticOnly\PowerSI.exe") } };
    }

    private static Task<RunObservation> Inspect(JobItem job, bool complete = true, ProcessSample[]? samples = null) =>
        new PowerSiRunner().InspectAsync(job, new AppSettings(),
            new ProcessSnapshot(DateTimeOffset.UtcNow, samples ?? [], complete), CancellationToken.None);

    private static void Marker(JobItem job, string marker, Guid? runId = null) =>
        File.WriteAllText(Path.Combine(job.Run!.DirectoryPath, "events.log"), $"{(runId ?? job.Run.Id):N} {marker}\n");

    private static PowerSiRunner Runner(Func<ProcessIdentity, (bool Alive, bool Readable, string? Detail)> identity,
        Func<ProcessIdentity, CancellationToken, Task<string?>> status) => (PowerSiRunner)Activator.CreateInstance(
            typeof(PowerSiRunner), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, [identity, status], null)!;

    private static async Task RetiredChildCompletion()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        var child = new ProcessIdentity(12312, rig.Clock.Now, @"C:\SyntheticOnly\S600.exe");
        run.Children.Add(child);
        File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"), $"{run.Id:N} OPENED\n{run.Id:N} BEGIN_REQUESTED\n");
        bool retired = false, rootAlive = true;
        string status = "Simulation running";
        var runner = Runner(identity =>
        {
            if (identity == child)
            {
                Check.That(!retired, "A retired child must never be queried after its PID is reused");
                return (false, true, null);
            }
            return (rootAlive, true, null);
        }, (_, _) => Task.FromResult<string?>(status));
        var snapshot = new ProcessSnapshot(rig.Clock.Now, [new ProcessSample(run.Process!, 0, 0, 0, 0)]);
        Check.Equal(RunStage.Running, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "Current-run start evidence must be retained while exited children are removed");
        Check.Equal(0, run.Children.Count, "Confirmed exited descendants must not accumulate");
        retired = true;
        status = "Simulation Done.";
        Check.Equal(RunStage.ReadyToSave, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "PID reuse after a confirmed exit must not obstruct fresh completion");
        await runner.RequestSaveAndExitAsync(job, CancellationToken.None);
        Marker(job, "SAVED");
        rootAlive = false;
        Check.Equal(RunStage.Succeeded, (await runner.InspectAsync(job, new(), snapshot with { Processes = [] }, CancellationToken.None)).Stage,
            "Saved run must finish once its actual root exits");
    }

    private static async Task ReusedChildCleanup()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var child = new ProcessIdentity(23640, rig.Clock.Now, @"C:\SyntheticOnly\S600.exe");
        job.Run!.Children.Add(child);
        job.Run.DirectoryPath = Path.Combine(rig.Store.DataDirectory, "runs", job.Run.Id.ToString("N"));
        await rig.InitializeAsync(new QueueDocument { Jobs = [job] });
        job = rig.Engine.Jobs.Single();
        var replacement = child with { StartedAt = child.StartedAt.AddHours(1), ImagePath = @"C:\SyntheticOnly\conhost.exe" };
        var runner = Runner(identity => identity == child ? (false, false, "Win32 5") : (false, true, null),
            (_, _) => throw new InvalidOperationException("Cleanup must not read GUI status"));
        var result = await runner.CloseFailedRunAsync(job,
            new ProcessSnapshot(rig.Clock.Now.AddHours(2), [new ProcessSample(replacement, 0, 0, 0, 0)]), CancellationToken.None);
        Check.Equal(CleanupState.Closed, result.State, "A current identity proves the persisted old child is gone despite access denial");
        Check.Equal(0, job.Run!.Children.Count, "Loaded historical identities must be reconciled too");
    }

    private static async Task LiveOrphanRecovery()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var child = new ProcessIdentity(25784, rig.Clock.Now, @"C:\SyntheticOnly\S600.exe");
        job.Run!.Children.Add(child);
        Marker(job, "SAVED");
        var runner = Runner(identity => (identity == child, true, null),
            (_, _) => throw new InvalidOperationException("Saved runs do not read GUI status"));
        Check.Equal(RunStage.Saving, (await runner.InspectAsync(job, new(), new(rig.Clock.Now, []), CancellationToken.None)).Stage,
            "A filtered snapshot may omit a live orphan after restart; direct identity verification must keep it");
        Check.Equal(child, job.Run.Children.Single(), "A live orphan must remain tracked until its exit is proven");
    }

    private static async Task ChildIdentityRecovery()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        var child = new ProcessIdentity(int.MaxValue - 1, rig.Clock.Now, @"C:\SyntheticOnly\solver.exe");
        run.Children.Add(child);
        File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"), $"{run.Id:N} OPENED\n{run.Id:N} BEGIN_REQUESTED\n");
        var snapshot = new ProcessSnapshot(rig.Clock.Now, [new ProcessSample(run.Process!, 0, 0, 0, 0)], true);
        bool childReadable = false;
        string status = "Simulation running";
        (bool, bool, string?) Identity(ProcessIdentity value) => value == child
            ? (false, childReadable, childReadable ? null : "Win32 5: access denied") : (true, true, null);
        Task<string?> Status(ProcessIdentity _, CancellationToken token) => Task.FromResult<string?>(status);
        var runner = Runner(Identity, Status);
        var waiting = await runner.InspectAsync(job, new(), snapshot, CancellationToken.None);
        Check.Equal(RunStage.ObservationPending, waiting.Stage, "A temporary child read error is a retryable observation");
        Check.That(waiting.Detail.Contains(child.Pid.ToString()) && waiting.Detail.Contains("solver.exe") && waiting.Detail.Contains("Win32 5"),
            "Diagnostic must identify the failed PID, image and error");
        Check.That(run.StartedObserved, "Root start evidence must not be lost because a child was unreadable");
        status = "Ready\nSimulation Done.";
        runner = Runner(Identity, Status);
        Check.Equal(RunStage.ObservationPending, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "Even a completed GUI cannot bypass an unreadable owned child");
        Check.That(!File.Exists(Path.Combine(run.DirectoryPath, "completion.txt")), "No completion authorization while identities are unreadable");
        childReadable = true;
        Check.Equal(RunStage.ReadyToSave, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "Persisted fresh start must allow completion after the identity recovers");
        await runner.RequestSaveAndExitAsync(job, CancellationToken.None);
        Check.Equal($"SAVE_EXIT {run.Id:N}", File.ReadAllText(Path.Combine(run.DirectoryPath, "control.txt")),
            "Recovery requests save only for the same run");
    }

    private static async Task RootIdentityRecovery()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"), $"{run.Id:N} OPENED\n{run.Id:N} BEGIN_REQUESTED\n");
        bool readable = false;
        int statusReads = 0;
        var runner = Runner(_ => (readable, readable, readable ? null : "Win32 5"), (_, _) =>
        { statusReads++; return Task.FromResult<string?>("Simulation Done."); });
        var snapshot = new ProcessSnapshot(rig.Clock.Now, [], true);
        Check.Equal(RunStage.ObservationPending, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "Unknown root identity must hold without abandoning the run");
        Check.Equal(0, statusReads, "Do not read status through an unverified root identity");
        readable = true;
        Check.Equal(RunStage.Starting, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "A Done status without fresh current-run start remains insufficient");
        Check.That(!File.Exists(Path.Combine(run.DirectoryPath, "completion.txt")), "Never authorize a stale completion");
    }

    private static async Task SavedWithUnreadableChild()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var child = new ProcessIdentity(int.MaxValue - 1, rig.Clock.Now, @"C:\SyntheticOnly\solver.exe");
        job.Run!.Children.Add(child);
        Marker(job, "SAVED");
        bool readable = false;
        var runner = Runner(value => (false, value != child || readable, "Win32 5"),
            (_, _) => throw new InvalidOperationException("SAVED should not read GUI status"));
        var snapshot = new ProcessSnapshot(rig.Clock.Now, [], true);
        Check.Equal(RunStage.ObservationPending, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "Save confirmation cannot prove an unreadable child has exited");
        readable = true;
        Check.Equal(RunStage.Succeeded, (await runner.InspectAsync(job, new(), snapshot, CancellationToken.None)).Stage,
            "Confirmed child exit must unblock the saved run");
    }

    private static async Task SaveIdentityRecovery()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        run.DirectoryPath = Path.Combine(rig.Store.DataDirectory, "runs", run.Id.ToString("N"));
        Directory.CreateDirectory(run.DirectoryPath);
        File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"), $"{run.Id:N} OPENED\n{run.Id:N} BEGIN_REQUESTED\n");
        rig.Probe.Processes.Add(new ProcessSample(run.Process!, 0, 0, 0, 0));
        string status = "Simulation running";
        bool denyNextIdentity = false, injectOnce = true;
        var runner = Runner(_ =>
        {
            bool readable = !denyNextIdentity;
            denyNextIdentity = false;
            return (readable, readable, readable ? null : "Win32 5");
        }, (_, _) =>
        {
            if (status == "Simulation Done." && injectOnce) { denyNextIdentity = true; injectOnce = false; }
            return Task.FromResult<string?>(status);
        });
        await runner.InspectAsync(job, new(), await rig.Probe.CaptureAsync(CancellationToken.None), CancellationToken.None);
        rig.Store.Save(new QueueDocument { Jobs = [job, new JobItem { FilePath = rig.CreateFile("next.spd"), Order = 1 }],
            Settings = new AppSettings { PowerSiPath = rig.CreateFile("PowerSI.exe") } });
        var engine = new SchedulerEngine(rig.Store, runner, rig.Probe, rig.Clock);
        await engine.InitializeAsync();
        engine.Start();
        status = "Simulation Done.";
        await engine.TickAsync();
        Check.That(engine.IsArmed, "An unreadable save-time identity must not permanently pause the queue");
        Check.That(!File.Exists(Path.Combine(run.DirectoryPath, "control.txt")), "Do not save through an unreadable identity");
        await engine.TickAsync();
        Check.That(engine.IsArmed, "Successful re-observation keeps subsequent work armed");
        Check.Equal($"SAVE_EXIT {run.Id:N}", File.ReadAllText(Path.Combine(run.DirectoryPath, "control.txt")),
            "Only fresh re-observation after identity recovery may deliver save");
        Check.Equal(JobStatus.Queued, engine.Jobs.Last().Status, "Later work still waits for confirmed save and exit");
    }

    private static async Task SavedAndGone()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        Marker(job, "SAVED");
        var result = await Inspect(job);
        Check.Equal(RunStage.Succeeded, result.Stage, "Current-run saved marker and confirmed exits should complete");
        Check.That(!result.ProcessAlive, "Exited synthetic identity must not appear alive");
    }

    private static async Task SavedWithIncompleteInventory()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        Marker(job, "SAVED");
        var result = await Inspect(job, complete: false);
        Check.Equal(RunStage.Saving, result.Stage, "Incomplete process inventory cannot authorize completion");
    }

    private static async Task ExitFailed()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        File.WriteAllText(Path.Combine(job.Run!.DirectoryPath, "events.log"),
            $"{job.Run.Id:N} SAVED\n{job.Run.Id:N} EXIT_FAILED\n");
        var result = await Inspect(job);
        Check.Equal(RunStage.Unknown, result.Stage, "An exit error must require reconciliation even after save confirmation");
        var error = Path.Combine(job.Run.DirectoryPath, "error.txt");
        foreach (var message in new[] { "", "cannot close\n", "\n\n", " \n" })
        {
            File.WriteAllText(error, message);
            Check.Equal(RunStage.Unknown, (await Inspect(job)).Stage, "Only a single LF is a verified legacy empty message");
        }
        File.WriteAllText(error, "\n");
        using (File.Open(error, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check.Equal(RunStage.Unknown, (await Inspect(job)).Stage, "An inaccessible error is not an empty Tcl message");
        job.Tool = SimulationTool.PowerDC;
        Check.Equal(RunStage.Unknown, (await Inspect(job)).Stage, "Do not override PowerDC error handling");
        job.Tool = SimulationTool.PowerSI;
        File.AppendAllText(Path.Combine(job.Run.DirectoryPath, "events.log"), $"{job.Run.Id:N} SAVE_FAILED\n");
        Check.Equal(RunStage.SaveFailed, (await Inspect(job)).Stage, "Conflicting save evidence cannot authorize completion");
        Marker(job, "EXIT_FAILED");
        Check.Equal(RunStage.Unknown, (await Inspect(job)).Stage, "Empty exit without SAVED is never success");
    }

    private static async Task<SchedulerEngine> Reattach(TestRig rig, JobItem job, PowerSiRunner runner)
    {
        job.Run!.DirectoryPath = Path.Combine(rig.Store.DataDirectory, "runs", job.Run.Id.ToString("N"));
        Directory.CreateDirectory(job.Run.DirectoryPath);
        rig.Store.Save(new QueueDocument { Jobs = [job, new JobItem { FilePath = rig.CreateFile("next-job.spd"), Order = 1 }],
            Settings = new AppSettings { PowerSiPath = rig.CreateFile("PowerSI.exe") } });
        var engine = new SchedulerEngine(rig.Store, runner, rig.Probe, rig.Clock);
        await engine.InitializeAsync();
        return engine;
    }

    private static async Task LegacyExitRecovery()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        job.Status = JobStatus.NeedsAttention;
        var run = job.Run!;
        var root = run.Process!;
        var other = root with { Pid = 32001 };
        var child = root with { Pid = 32002, ImagePath = @"C:\SyntheticOnly\solver.exe" };
        bool alive = true, solver = true;
        var runner = Runner(id => (id == root ? alive : solver, true, null), (_, _) => throw new Exception("No repeat UI read"));
        var engine = await Reattach(rig, job, runner);
        string file = Path.Combine(run.DirectoryPath, "events.log");
        File.WriteAllText(file, $"{run.Id:N} SAVED\n{run.Id:N} EXIT_FAILED\n");
        File.WriteAllBytes(Path.Combine(run.DirectoryPath, "error.txt"), [10]);
        rig.Probe.Processes.Add(new(root, 1, 0, 0, 0, Signal: ProcessSignal.Completed));
        rig.Probe.Processes.Add(new(other, 1, 0, 0, 0, Signal: ProcessSignal.Running));
        await engine.TickAsync();
        Check.Equal(JobStatus.Saving, engine.Jobs[0].Status, "A still-live GUI cannot finish even with a saved marker");
        Check.That(engine.MonitoringDetails.Contains("다른 창 PID 32001") && engine.MonitoringDetails.Contains("저장 확인"),
            "The operator must see which GUI is excluded");
        alive = false;
        await engine.TickAsync();
        Check.Equal(JobStatus.Saving, engine.Jobs[0].Status, "Wait for a stale sample to disappear too");
        rig.Probe.Processes[0] = new(root with { StartedAt = root.StartedAt.AddMinutes(1) }, 1, 0, 0, 0);
        rig.Probe.Processes.Add(new(child, root.Pid, 0, 0, 0, SimulationRoot: root));
        await engine.TickAsync();
        Check.Equal(child, engine.Jobs[0].Run!.Children.Single(), "Child survives the root exiting between captures");
        rig.Probe.Processes.RemoveAt(2);
        engine = new SchedulerEngine(rig.Store, runner, rig.Probe, rig.Clock);
        await engine.InitializeAsync();
        await engine.TickAsync();
        Check.Equal(JobStatus.Saving, engine.Jobs[0].Status, "A known orphan is checked even after restart");
        solver = false;
        rig.Probe.DiskActivePercent = 90;
        await engine.TickAsync();
        rig.Probe.DiskActivePercent = 0;
        await engine.TickAsync();
        Check.Equal(JobStatus.Saving, engine.Jobs[0].Status, "Do not skip disk recovery");
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await engine.TickAsync();
        Check.Equal(JobStatus.Completed, engine.Jobs[0].Status, "A reused PID and unrelated PowerSI cannot hold the old run");
        Check.That(!engine.IsArmed && engine.Jobs[1].Status == JobStatus.Queued &&
            !File.Exists(Path.Combine(run.DirectoryPath, "control.txt")), "Do not re-arm or issue another command during recovery");
    }

    private static async Task PendingExit()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        run.RequiresScriptPid = true;
        bool alive = true;
        var runner = Runner(_ => (alive, true, null), (_, _) => throw new Exception("Already saved"));
        var engine = await Reattach(rig, job, runner);
        engine.Start();
        File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"),
            $"{run.Id:N} SCRIPT_PID {run.Process!.Pid}\n{run.Id:N} SAVED\n{run.Id:N} EXIT_PENDING\n");
        await engine.TickAsync();
        Check.That(engine.Jobs[0].Run!.SaveConfirmedAt.HasValue && engine.IsArmed, "Expose saved state without disarming");
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        await engine.TickAsync();
        Check.That(engine.IsArmed && engine.Jobs[0].Status == JobStatus.NeedsAttention && engine.Jobs[1].Status == JobStatus.Queued,
            "A delayed GUI should be actionable without advancing");
        alive = false;
        await engine.TickAsync();
        Check.That(engine.IsArmed && engine.Jobs[0].Status == JobStatus.Completed, "Late exit resumes an armed queue");
        Check.That(!File.Exists(Path.Combine(run.DirectoryPath, "control.txt")), "Never repeat the save");
    }

    private static async Task ScriptOwnership()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        run.RequiresScriptPid = true;
        var runner = Runner(_ => (true, true, null), (_, _) => throw new Exception("Unverified GUI"));
        foreach (string pid in new[] { "", $"{run.Id:N} SCRIPT_PID 101\n", $"{Guid.NewGuid():N} SCRIPT_PID {run.Process!.Pid}\n" })
        {
            File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"), pid + $"{run.Id:N} START_REJECTED\n");
            var snapshot = new ProcessSnapshot(rig.Clock.Now, []);
            Check.Equal(RunStage.Unknown, (await runner.InspectAsync(job, new(), snapshot, default)).Stage, "Wrong script cannot drive the run");
            Check.Equal(CleanupState.Unsafe, (await runner.CloseFailedRunAsync(job, snapshot, default)).State, "Do not close a mismatched interpreter");
            Check.That(!File.Exists(Path.Combine(run.DirectoryPath, "control.txt")), "No control command for an unverified PID");
        }
    }

    private static async Task LateOwnershipChange()
    {
        foreach (bool changeScript in new[] { false, true })
        {
            using var rig = new TestRig();
            var job = Job(rig);
            var run = job.Run!;
            run.RequiresScriptPid = true;
            var events = Path.Combine(run.DirectoryPath, "events.log");
            File.WriteAllText(events, $"{run.Id:N} SCRIPT_PID {run.Process!.Pid}\n{run.Id:N} OPENED\n{run.Id:N} BEGIN_REQUESTED\n");
            bool live = true;
            int reads = 0;
            var runner = Runner(_ => (live, true, null), (_, _) =>
            {
                if (++reads == 3)
                {
                    if (changeScript) File.AppendAllText(events, $"{run.Id:N} SCRIPT_PID 321\n");
                    else live = false;
                }
                return Task.FromResult<string?>(reads == 1 ? "Simulation running" : "Simulation Done.");
            });
            var snapshot = new ProcessSnapshot(rig.Clock.Now, []);
            await runner.InspectAsync(job, new(), snapshot, default);
            Check.Equal(RunStage.ReadyToSave, (await runner.InspectAsync(job, new(), snapshot, default)).Stage, "Initial PID matches");
            try { await runner.RequestSaveAndExitAsync(job, default); }
            catch (CompletionChangedException) { }
            Check.That(reads == 3 && !File.Exists(Path.Combine(run.DirectoryPath, "control.txt")), "Never send a token after an ownership change");
        }
    }

    private static async Task MissingRoot()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        var child = run.Process! with { Pid = 1200, ImagePath = @"C:\SyntheticOnly\solver.exe" };
        run.Children.Add(child);
        var runner = Runner(id => (id == child, true, null), (_, _) => throw new Exception("No verified root"));
        File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"), $"{run.Id:N} OPENED\n{run.Id:N} BEGIN_REQUESTED\n");
        var snapshot = new ProcessSnapshot(rig.Clock.Now, [new(run.Process!, 1, 0, 0, 0, Signal: ProcessSignal.Completed)]);
        Check.Equal(RunStage.Unknown, (await runner.InspectAsync(job, new(), snapshot, default)).Stage, "A live child cannot authorize a stale root");
        File.WriteAllText(Path.Combine(run.DirectoryPath, "control.txt"), $"SAVE_EXIT {run.Id:N}");
        Check.Equal(RunStage.Unknown, (await runner.InspectAsync(job, new(), snapshot, default)).Stage, "An exit without SAVED cannot wait forever for a dead GUI");
    }

    private static async Task ChangedAtSave()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var run = job.Run!;
        var statuses = new Queue<string>(["Simulation running", "Simulation Done.", "Busy", "Simulation Done.", "Simulation Done."]);
        var runner = Runner(_ => (true, true, null), (_, _) => Task.FromResult<string?>(statuses.Dequeue()));
        var engine = await Reattach(rig, job, runner);
        engine.Start();
        File.WriteAllText(Path.Combine(run.DirectoryPath, "events.log"), $"{run.Id:N} OPENED\n{run.Id:N} BEGIN_REQUESTED\n");
        await engine.TickAsync();
        await engine.TickAsync();
        Check.That(engine.IsArmed && engine.Jobs[0].Status == JobStatus.Running && !engine.Jobs[0].Run!.SaveRequested &&
            !File.Exists(Path.Combine(run.DirectoryPath, "control.txt")), "Recheck after a busy signal without delivering the command");
        await engine.TickAsync();
        Check.Equal($"SAVE_EXIT {run.Id:N}", File.ReadAllText(Path.Combine(run.DirectoryPath, "control.txt")), "A fresh transition releases the same job");
    }

    private static async Task SavedWithDescendant()
    {
        foreach (string image in new[] { "solver.exe", "BbsCon.exe" })
        {
            using var rig = new TestRig();
            var job = Job(rig);
            var child = new ProcessIdentity(int.MaxValue - 1, rig.Clock.Now, Path.Combine(@"C:\SyntheticOnly", image));
            job.Run!.Children.Add(child);
            Marker(job, "SAVED");
            var result = await Inspect(job, samples: [new ProcessSample(child, int.MaxValue, 0, 1024, 0)]);
            Check.Equal(RunStage.Saving, result.Stage, "External overlap permission must not bypass owned solver/BBS cleanup");
            Check.That(result.ProcessAlive, "Known descendant must count as alive");
        }
    }

    private static async Task ForeignSavedMarker()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        Marker(job, "SAVED", Guid.NewGuid());
        Check.Equal(RunStage.Unknown, (await Inspect(job)).Stage, "Another run's marker cannot be adopted");
    }

    private static async Task UndeliveredSaveIntent()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        job.Run!.SaveRequested = true;
        Check.Equal(RunStage.Unknown, (await Inspect(job)).Stage, "Persisted intent alone cannot claim the save command was delivered");
    }

    private static async Task IdempotentSaveToken()
    {
        using var rig = new TestRig();
        var job = Job(rig);
        var path = Path.Combine(job.Run!.DirectoryPath, "control.txt");
        var token = $"SAVE_EXIT {job.Run.Id:N}";
        File.WriteAllText(path, token);
        var runner = new PowerSiRunner();
        await runner.RequestSaveAndExitAsync(job, CancellationToken.None);
        await runner.RequestSaveAndExitAsync(job, CancellationToken.None);
        Check.Equal(token, File.ReadAllText(path), "Idempotent recovery must preserve the delivered token");
        Check.That(job.Run.SaveRequested, "Recovered token should reconcile persisted intent");
    }
}
