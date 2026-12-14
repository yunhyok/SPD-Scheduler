using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using SPDScheduler.Core;

namespace SPDScheduler.Windows;

public sealed class PowerSiRunner : IPowerSiRunner
{
    private readonly ConcurrentDictionary<Guid, EvidenceState> evidence = new();
    private readonly Func<ProcessIdentity, (bool Alive, bool Readable, string? Detail)> identityState;
    private readonly Func<ProcessIdentity, CancellationToken, Task<string?>> readStatus;

    public PowerSiRunner() : this(WindowsProcessProbe.IdentityState, WindowsTextWorker.ReadAsync) { }

    internal PowerSiRunner(Func<ProcessIdentity, (bool Alive, bool Readable, string? Detail)> identityState,
        Func<ProcessIdentity, CancellationToken, Task<string?>> readStatus)
    {
        this.identityState = identityState;
        this.readStatus = readStatus;
    }

    private sealed class EvidenceState
    {
        internal bool SawNonCompletedUi, Started, Completed;
        internal bool CompletedViaUi;
        internal bool WaitingForPowerSiEnd, CompletedViaPowerSiLog;
        internal DateTimeOffset? CompletionAt;
        internal readonly Dictionary<ProcessIdentity, (double Cpu, ulong Io)> Counters = [];
        internal CompletionRule? Rule;
        internal bool RuleChecked;
        internal bool RuleStarted;
        internal string? ObservedLog;
        internal string? CompletedPowerDcLog;
    }
    private sealed record Freshness(Guid RunId, bool SawNonCompletedUi, bool Started, bool RuleStarted, bool WaitingForPowerSiEnd = false);
    public sealed record LogEvidence(bool Started, bool Completed, bool NewerStart, bool Blocked, bool Reliable);

    public void ValidateConfiguration(AppSettings settings, SimulationTool tool = SimulationTool.PowerSI)
    {
        if (!Enum.IsDefined(tool)) throw new ArgumentException("지원하지 않는 실행 프로그램입니다.", nameof(tool));
        if (tool == SimulationTool.PowerDC)
            settings.PowerDcPath = PowerSiDiscovery.ResolveExecutablePath(settings.PowerDcPath, tool);
        else settings.PowerSiPath = PowerSiDiscovery.ResolveExecutablePath(settings.PowerSiPath, tool);
    }

    public async Task<ProcessIdentity> LaunchAsync(JobItem job, AppSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateConfiguration(settings, job.Tool);
        string executable = job.Tool == SimulationTool.PowerDC ? settings.PowerDcPath : settings.PowerSiPath;
        string spd = Path.GetFullPath(job.FilePath);
        if (!File.Exists(spd) || !Path.GetExtension(spd).Equals(".spd", StringComparison.OrdinalIgnoreCase)) throw new IOException("SPD file is unavailable.");
        var run = job.Run ??= new RunRecord();
        if (run.Process != null) throw new InvalidOperationException("This run already has a process identity.");
        if (string.IsNullOrWhiteSpace(run.DirectoryPath))
            run.DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SPDScheduler", "runs", run.Id.ToString("N"));
        run.DirectoryPath = Path.GetFullPath(run.DirectoryPath);
        Directory.CreateDirectory(run.DirectoryPath);
        if (Directory.EnumerateFileSystemEntries(run.DirectoryPath).Any()) throw new IOException("The run folder must be new and empty.");
        run.CreatedAt = DateTimeOffset.UtcNow;
        var script = Path.Combine(run.DirectoryPath, "run.tcl");
        await File.WriteAllTextAsync(script, CreateScript(run.Id, spd, run.DirectoryPath, job.Tool, job.ThreadCount), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(spd)!, UseShellExecute = false, CreateNoWindow = false
        };
        start.ArgumentList.Add("-tcl");
        start.ArgumentList.Add(script);
        // Native per-run log files survive scheduler exit without a redirected pipe dependency.
        using var process = new Process { StartInfo = start };
        cancellationToken.ThrowIfCancellationRequested();
        try { if (!process.Start()) throw new IOException($"{job.Tool} did not start."); }
        catch { process.Dispose(); throw; }
        ProcessIdentity identity;
        try
        {
            identity = WindowsProcessProbe.LaunchedIdentity(process.Id, process.SafeHandle);
            if (!(job.Tool == SimulationTool.PowerDC ? WindowsProcessProbe.IsPowerDc(identity.ImagePath) :
                WindowsProcessProbe.IsPowerSi(identity.ImagePath)))
                throw new InvalidOperationException("시작한 프로그램의 실제 실행 파일을 확인할 수 없습니다.");
            run.RequiresScriptPid = true;
        }
        catch
        {
            run.FailureReason = $"{job.Tool} was launched but its identity could not be established; manual inspection required.";
            throw;
        }
        run.Process = identity;
        evidence[run.Id] = new();
        return identity;
    }

    public async Task<RunObservation> InspectAsync(JobItem job, AppSettings settings, ProcessSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = job.Run ?? throw new InvalidOperationException("Run record is missing.");
        if (run.Process == null) return new(RunStage.Unknown, "Run process identity is missing.", false);
        RefreshChildren(run, snapshot);
        var owned = snapshot.Processes.Where(p => IsOwned(run, p.Identity)).ToArray();
        var identities = run.Children.Prepend(run.Process).Select(identity => (Identity: identity, State: identityState(identity))).ToArray();
        bool identitiesReadable = identities.All(identity => identity.State.Readable);
        bool alive = !identitiesReadable || owned.Length != 0 || identities.Any(identity => identity.State.Alive);
        bool activity = false;
        var state = evidence.GetOrAdd(run.Id, _ => LoadEvidence(run));
        InvalidateCompletion(run, state);
        if (!identities[0].State.Readable) return PendingIdentity();
        foreach (var sample in owned)
        {
            if (state.Counters.TryGetValue(sample.Identity, out var before))
                activity |= sample.CpuSeconds > before.Cpu || sample.IoBytes > before.Io;
            state.Counters[sample.Identity] = (sample.CpuSeconds, sample.IoBytes);
        }
        var markers = ReadMarkers(run);
        if (markers.Count > 0 && ScriptPidError(run, markers) is { } ownershipError)
            return new(RunStage.Unknown, ownershipError, true, activity);
        if (markers.Contains("SAVE_FAILED")) return new(RunStage.SaveFailed, $"{job.Tool} 저장 오류 · 실행 폴더의 error.txt를 확인하세요.", alive, activity);
        if (markers.Contains("SAVED") && (markers.Contains("START_REJECTED") || markers.Contains("BEGIN_FAILED")))
            return new(RunStage.Unknown, "시작 실패와 저장 완료 기록이 함께 있습니다. 실행 로그를 확인하세요.", alive, activity);
        if (markers.Contains("SAVED"))
        {
            evidence.TryRemove(run.Id, out _);
            if (!identitiesReadable) return PendingIdentity();
            return InspectSaved(job, run, snapshot, markers, alive, identities[0].State.Alive, activity);
        }
        if (markers.Contains("EXIT_FAILED") || markers.Contains("EXIT_PENDING"))
            return new(RunStage.Unknown, "저장 완료 기록 없이 종료 요청이 기록됐습니다. 저장 결과를 확인하세요.", alive, activity);
        if (markers.Contains("START_REJECTED"))
        {
            string reason = ReadTail(Path.Combine(run.DirectoryPath, "error.txt")).Trim();
            return new(state.Started || run.StartedObserved ? RunStage.RuntimeFailed : RunStage.StartFailed,
                reason.Length == 0 ? "Tcl 시작 명령 실패 · 실행 폴더의 error.txt를 확인하세요." : reason[..Math.Min(reason.Length, 512)], alive, activity);
        }
        if (markers.Contains("BEGIN_FAILED")) return new(RunStage.RuntimeFailed, "begin simulation failed; solver activity is uncertain and the process is preserved.", alive, activity);
        if (!identities[0].State.Alive)
            return new(RunStage.Unknown, $"{job.Tool} PID {run.Process.Pid} 종료 · 이번 실행의 저장 완료 기록이 없습니다. 결과를 확인하세요.", alive, activity);
        if (TokenMatches(run, "SAVE_EXIT", "control.txt")) return identitiesReadable
            ? new(RunStage.Saving, "해석 완료 · 저장 요청 전달 · 저장 결과 확인 중", alive, activity) : PendingIdentity();
        if (!markers.Contains("OPENED")) return identitiesReadable
            ? new(RunStage.Starting, "Waiting for the new GUI to execute its Tcl script.", true, activity) : PendingIdentity();

        string output = ReadTail(Path.Combine(run.DirectoryPath, "output.log"));
        bool beginRequested = markers.Contains("BEGIN_REQUESTED");
        string dcLog = job.Tool == SimulationTool.PowerDC && beginRequested ? ReadPowerDcLog(job) : "";
        if (beginRequested && (HasPreprocessingProgress(output, run.CreatedAt, job.Tool) ||
            HasPreprocessingProgress(dcLog, run.CreatedAt, job.Tool))) state.Started = true;
        var si = job.Tool == SimulationTool.PowerSI && beginRequested
            ? PowerSiProgress(output, run.CreatedAt, state.WaitingForPowerSiEnd) : default;
        state.WaitingForPowerSiEnd = si.Pending;
        var status = await readStatus(run.Process, cancellationToken).ConfigureAwait(false);
        bool uiCompleted = false;
        var uiSignal = WindowsProcessProbe.ClassifyStatus(status);
        if (uiSignal == ProcessSignal.None)
            uiSignal = owned.FirstOrDefault(sample => sample.Identity == run.Process)?.Signal ?? ProcessSignal.None;
        if (status != null)
        {
            var lines = status.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            bool done = lines.Any(line => line.Equals("Simulation Done.", StringComparison.Ordinal));
            bool containsDone = lines.Any(line => line.Equals("Simulation Done.", StringComparison.OrdinalIgnoreCase));
            bool simulation = lines.Any(line => line.StartsWith("Simulation", StringComparison.OrdinalIgnoreCase) && !line.Equals("Simulation Done.", StringComparison.OrdinalIgnoreCase));
            if (simulation && !containsDone && beginRequested) state.Started = true;
            // Log start is not completion: require a readable transition away from any old Done pane.
            if (beginRequested && state.Started && !containsDone && !string.IsNullOrWhiteSpace(status)) state.SawNonCompletedUi = true;
            if (done && state.SawNonCompletedUi && beginRequested)
                uiCompleted = true;
        }
        if (uiSignal is ProcessSignal.Running or ProcessSignal.Suspended or ProcessSignal.LicenseWaiting or ProcessSignal.Error)
        {
            run.StartedObserved |= state.Started;
            await PersistEvidenceAsync(run, state, cancellationToken).ConfigureAwait(false);
            if (!identitiesReadable) return PendingIdentity();
            return new(RunStage.Running, $"{job.Tool} PID {run.Process.Pid} · 상태 표시줄 {uiSignal} · 저장 및 다음 작업 대기", true, activity);
        }

        if (!state.RuleChecked)
        {
            state.Rule = await FindRuleAsync(job.FilePath, settings.CompletionRules.Where(rule => rule.Tool == job.Tool), cancellationToken).ConfigureAwait(false);
            state.RuleChecked = true;
            run.Workflow = state.Rule?.Workflow;
        }
        var log = new LogEvidence(state.RuleStarted, false, false, false, true);
        if (state.Rule != null && markers.Contains("BEGIN_REQUESTED"))
        {
            log = EvaluateLogEvidence(output, state.Rule, state.RuleStarted);
            if (log.Reliable && log.Started) { state.RuleStarted = true; state.Started = true; }
        }
        bool unblocked = log.Reliable && !log.NewerStart && !log.Blocked && !si.Pending;
        state.CompletedViaPowerSiLog = si.Completed && state.Started && markers.Contains("BEGIN_RETURNED") && unblocked;
        state.CompletedViaUi = uiCompleted && unblocked && !state.CompletedViaPowerSiLog;
        if (markers.Contains("BEGIN_RETURNED") && unblocked && PowerDcIrDropCompleted(dcLog, run.CreatedAt))
        {
            state.Started = true;
            state.CompletedPowerDcLog = dcLog;
        }
        state.Completed = state.CompletedViaUi || state.CompletedViaPowerSiLog || (log.Completed && unblocked) || state.CompletedPowerDcLog != null;
        run.StartedObserved |= state.Started;
        await PersistEvidenceAsync(run, state, cancellationToken).ConfigureAwait(false);
        if (!identitiesReadable) return PendingIdentity();
        if (state.Completed && snapshot.Complete)
        {
            state.CompletionAt = DateTimeOffset.UtcNow;
            state.ObservedLog = output;
            await WriteTokenAsync(run, "COMPLETION_OBSERVED", "completion.txt", cancellationToken).ConfigureAwait(false);
            string source = state.CompletedViaPowerSiLog ? "PowerSI simulation completed" :
                state.CompletedPowerDcLog != null ? "PowerDC IR Drop 결과 기록" :
                state.CompletedViaUi ? "상태 표시줄 전이" : "사용자 로그 규칙";
            return new(RunStage.ReadyToSave, $"해석 완료 · PID {run.Process.Pid} · {source} · 저장 전 재확인", true, activity);
        }
        if (si.Pending && state.Started)
            return new(RunStage.Running, "PowerSI AFS·AC-DC 후처리 · 최종 해석 완료 로그 대기", true, activity);
        if (state.Started && !state.Completed && uiSignal == ProcessSignal.Completed)
            return new(RunStage.CompletionUnconfirmed,
                "완료 문구가 있지만 이번 실행의 미완료 → 완료 전이를 확인하지 못했습니다. 계속 재확인합니다. 실제 완료와 결과 저장을 직접 확인한 경우 수동 완료 처리할 수 있습니다.", true, activity);
        return new(state.Started ? RunStage.Running : RunStage.Starting,
            state.Started ? "현재 실행의 시작을 확인했습니다. 완료 신호를 기다리는 중입니다." :
            markers.Contains("BEGIN_RETURNED") ? "begin simulation returned; completion is not yet confirmed." : "Waiting for fresh simulation status or a matching workflow log rule.", true, activity);

        RunObservation PendingIdentity()
        {
            string detail = string.Join("; ", identities.Where(item => !item.State.Readable).Select(item =>
                $"PID {item.Identity.Pid} ({Path.GetFileName(item.Identity.ImagePath)}): {item.State.Detail ?? "조회 실패"}"));
            return new(RunStage.ObservationPending, "프로세스 확인 재시도 대기 · " + detail, true, activity);
        }
    }

    private static RunObservation InspectSaved(JobItem job, RunRecord run, ProcessSnapshot snapshot,
        HashSet<string> markers, bool alive, bool rootAlive, bool activity)
    {
        string process = $"{job.Tool} PID {run.Process!.Pid}";
        if (markers.Contains("EXIT_FAILED") && !LegacyEmptyExit(job, run))
            return new(RunStage.Unknown, $"저장 완료 · {process} 종료 오류 · error.txt와 해당 창을 확인하세요.", alive, activity, true);
        if (!snapshot.Complete)
            return new(RunStage.Saving, "저장 완료 · 프로세스 목록 재확인 중", true, activity, true);
        if (!alive)
            return new(RunStage.Succeeded, $"{process} 저장 완료 · 해당 프로세스와 하위 프로세스 종료 확인", false, activity, true);
        if (!rootAlive && run.Children.Count == 0)
            return new(RunStage.Saving, $"해석·저장 완료 · {process} 종료 후 목록 재확인 중", true, activity, true);
        string waiting = rootAlive ? process : "하위 프로세스 PID " + string.Join(", ", run.Children.Select(child => child.Pid));
        if (rootAlive && markers.Contains("EXIT_FAILED"))
            return new(RunStage.Saving, $"저장 완료 · 이전 버전에서 열린 {process} 창을 정상 종료한 뒤 [지금 확인]을 누르세요.", true, activity, true);
        return new(RunStage.Saving, $"해석·저장 완료 · {waiting} 종료 확인 대기", true, activity, true);
    }

    private static bool LegacyEmptyExit(JobItem job, RunRecord run)
    {
        // Before v0.2.9 PowerSI wrote a single LF even when catch returned an empty message.
        // A missing, inaccessible or truncated file must not be mistaken for that signature.
        if (job.Tool != SimulationTool.PowerSI || run.RequiresScriptPid) return false;
        try
        {
            using var file = File.OpenRead(Path.Combine(run.DirectoryPath, "error.txt"));
            return file.ReadByte() == '\n' && file.ReadByte() == -1;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? ScriptPidError(RunRecord run, HashSet<string> markers)
    {
        var recorded = markers.Where(marker => marker.StartsWith("SCRIPT_PID ", StringComparison.Ordinal)).ToArray();
        if (!run.RequiresScriptPid && recorded.Length == 0) return null;
        if (recorded.Length == 1 && recorded[0] == "SCRIPT_PID " + run.Process!.Pid.ToString(CultureInfo.InvariantCulture)) return null;
        string actual = recorded.Length == 1 ? recorded[0]["SCRIPT_PID ".Length..] : "미확인";
        return $"실행 PID {run.Process!.Pid} · Tcl PID {actual} · 프로세스 일치 여부를 확인할 수 없어 제어를 보류합니다.";
    }

    public async Task RequestSaveAndExitAsync(JobItem job, CancellationToken cancellationToken)
    {
        var run = job.Run ?? throw new InvalidOperationException("Run record is missing.");
        if (TokenMatches(run, "SAVE_EXIT", "control.txt")) { run.SaveRequested = true; return; }
        if (!TokenMatches(run, "COMPLETION_OBSERVED", "completion.txt")) throw new InvalidOperationException("Fresh completion evidence is required before saving and exiting.");
        if (run.Process == null) throw new InvalidOperationException("Owned simulation process identity is missing.");
        var identity = identityState(run.Process);
        // Without a delivered control token, the next inspection must observe completion again.
        if (!identity.Readable) throw new CompletionChangedException($"저장 전 PID {run.Process.Pid} 재확인 대기 · {identity.Detail}");
        if (!identity.Alive) throw new InvalidOperationException("Owned simulation process identity changed.");
        if (!evidence.TryGetValue(run.Id, out var state) || !state.Completed || state.CompletionAt == null ||
            DateTimeOffset.UtcNow - state.CompletionAt > TimeSpan.FromSeconds(10)) throw new CompletionChangedException("저장 전 완료 상태 재확인 대기");
        var status = await readStatus(run.Process, cancellationToken).ConfigureAwait(false);
        if (WindowsProcessProbe.ClassifyStatus(status) is ProcessSignal.Running or ProcessSignal.Suspended or ProcessSignal.LicenseWaiting or ProcessSignal.Error)
        {
            InvalidateCompletion(run, state);
            throw new CompletionChangedException("저장 직전 실행 또는 대기 신호 감지 · 완료 상태 재확인 대기");
        }
        if (state.CompletedViaUi && (status == null || !status.Split('\n').Any(line => line.Trim().Equals("Simulation Done.", StringComparison.Ordinal))))
        {
            InvalidateCompletion(run, state);
            throw new CompletionChangedException("저장 직전 상태 표시줄 완료 문구 재확인 대기");
        }
        string output = ReadTail(Path.Combine(run.DirectoryPath, "output.log"));
        if (job.Tool == SimulationTool.PowerSI && (PowerSiProgress(output, run.CreatedAt, state.WaitingForPowerSiEnd).Pending ||
            state.CompletedViaPowerSiLog && output != state.ObservedLog))
        {
            InvalidateCompletion(run, state);
            throw new CompletionChangedException("PowerSI 해석 로그 변경 · 완료 상태 재확인 대기");
        }
        if (state.CompletedPowerDcLog != null && ReadPowerDcLog(job) != state.CompletedPowerDcLog)
        {
            InvalidateCompletion(run, state);
            throw new CompletionChangedException("PowerDC 해석 로그가 변경되어 저장 전 완료 상태를 다시 확인해야 합니다.");
        }
        if (state.Rule != null)
        {
            var log = EvaluateLogEvidence(output, state.Rule, state.RuleStarted);
            if (!log.Reliable || log.NewerStart || log.Blocked ||
                (!state.CompletedViaUi && !state.CompletedViaPowerSiLog && state.CompletedPowerDcLog == null && (!log.Completed || output != state.ObservedLog)))
            {
                InvalidateCompletion(run, state);
                throw new CompletionChangedException("사용자 로그 규칙 변경 또는 진행 신호 감지 · 완료 상태 재확인 대기");
            }
        }
        // Status reading can outlive a GUI. Recheck both the OS identity and the Tcl host at delivery.
        identity = identityState(run.Process);
        if (!identity.Alive || !identity.Readable)
            throw new CompletionChangedException($"저장 직전 PID {run.Process.Pid} 변경 또는 조회 실패 · 재확인 대기");
        var markers = ReadMarkers(run);
        if (ScriptPidError(run, markers) is { } error) throw new CompletionChangedException(error);
        if (!markers.Contains("OPENED") || !markers.Contains("BEGIN_REQUESTED") ||
            markers.Overlaps(["START_REJECTED", "BEGIN_FAILED", "SAVED", "SAVE_FAILED", "EXIT_FAILED", "EXIT_PENDING"]))
            throw new CompletionChangedException("저장 직전 실행 기록 변경 · 재확인 대기");
        await WriteTokenAsync(run, "SAVE_EXIT", "control.txt", cancellationToken).ConfigureAwait(false);
        run.SaveRequested = true;
    }

    public async Task<CleanupResult> CloseFailedRunAsync(JobItem job, ProcessSnapshot snapshot, CancellationToken cancellationToken)
    {
        var run = job.Run ?? throw new InvalidOperationException("Run record is missing.");
        RefreshChildren(run, snapshot);
        bool alive = snapshot.Processes.Any(p => IsOwned(run, p.Identity));
        var identities = (run.Process == null ? run.Children : run.Children.Prepend(run.Process)).Select(identityState).ToArray();
        alive |= identities.Any(identity => identity.Alive);
        if (run.Children.Select(identityState).Any(identity => identity.Alive || !identity.Readable))
            return new(CleanupState.Unsafe, "An owned solver child is alive or unreadable; cleanup is blocked.");
        if (!alive && snapshot.Complete && identities.All(identity => identity.Readable)) return new(CleanupState.Closed, "All owned processes have exited.");
        var markers = ReadMarkers(run);
        if (run.Process != null && ScriptPidError(run, markers) is { } error) return new(CleanupState.Unsafe, error);
        if (!markers.Contains("START_REJECTED") || run.StartedObserved || run.SaveRequested)
            return new(CleanupState.Unsafe, "No confirmed rejected start; the simulation process is preserved.");
        if (snapshot.Processes.Any(p => run.Children.Any(child => WindowsProcessProbe.SameIdentity(child, p.Identity))))
            return new(CleanupState.Unsafe, "An owned solver child remains; cleanup waits for manual confirmation.");
        if (!snapshot.Complete || run.Process == null || !identityState(run.Process).Alive)
            return new(CleanupState.Unsafe, "Process ownership cannot be confirmed.");
        if (markers.Contains("CLEANUP_FAILED")) return new(CleanupState.Unsafe, "The simulation application rejected no-save cleanup; inspect its GUI.");
        await WriteTokenAsync(run, "ABORT_NO_SAVE", "control.txt", cancellationToken).ConfigureAwait(false);
        run.CleanupRequestedAt ??= DateTimeOffset.UtcNow;
        return new(CleanupState.Pending, "Requested no-save exit of this run only; waiting for process exit.");
    }

    private static bool IsOwned(RunRecord run, ProcessIdentity identity) =>
        run.Process != null && WindowsProcessProbe.SameIdentity(run.Process, identity) ||
        run.Children.Any(child => WindowsProcessProbe.SameIdentity(child, identity));

    private void RefreshChildren(RunRecord run, ProcessSnapshot snapshot)
    {
        // Retire proven exits before Windows reuses their PIDs; absence from a filtered snapshot alone is insufficient.
        run.Children.RemoveAll(child =>
        {
            var current = snapshot.Processes.FirstOrDefault(sample => sample.Identity.Pid == child.Pid && sample.Accessible);
            if (current != null) return child.StartedAt != current.Identity.StartedAt;
            var state = identityState(child);
            return state.Readable && !state.Alive;
        });
        bool changed;
        do
        {
            changed = false;
            foreach (var sample in snapshot.Processes)
            {
                if (IsOwned(run, sample.Identity)) continue;
                if (sample.SimulationRoot != null)
                {
                    if (IsOwned(run, sample.SimulationRoot))
                    { run.Children.Add(sample.Identity); changed = true; }
                    continue;
                }
                var parent = snapshot.Processes.FirstOrDefault(p => p.Identity.Pid == sample.ParentPid);
                if (parent != null && IsOwned(run, parent.Identity) && sample.Identity.StartedAt >= parent.Identity.StartedAt)
                { run.Children.Add(sample.Identity); changed = true; }
            }
        } while (changed);
    }

    private static HashSet<string> ReadMarkers(RunRecord run)
    {
        string prefix = run.Id.ToString("N") + " ";
        return ReadTail(Path.Combine(run.DirectoryPath, "events.log")).Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => line[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
    }

    private static EvidenceState LoadEvidence(RunRecord run)
    {
        try
        {
            string path = Path.Combine(run.DirectoryPath, "freshness.json");
            if (new FileInfo(path).Length > 4096) return new();
            var saved = JsonSerializer.Deserialize<Freshness>(File.ReadAllText(path));
            return saved?.RunId == run.Id ? new EvidenceState
            { SawNonCompletedUi = saved.SawNonCompletedUi, Started = saved.Started, RuleStarted = saved.RuleStarted,
                WaitingForPowerSiEnd = saved.WaitingForPowerSiEnd } : new();
        }
        catch (IOException) { return new(); }
        catch (UnauthorizedAccessException) { return new(); }
        catch (JsonException) { return new(); }
    }

    private static async Task PersistEvidenceAsync(RunRecord run, EvidenceState state, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(run.DirectoryPath)) return;
        Directory.CreateDirectory(run.DirectoryPath);
        string path = Path.Combine(run.DirectoryPath, "freshness.json");
        string text = JsonSerializer.Serialize(new Freshness(run.Id, state.SawNonCompletedUi, state.Started, state.RuleStarted, state.WaitingForPowerSiEnd));
        if (File.Exists(path) && await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false) == text) return;
        await File.WriteAllTextAsync(path + ".tmp", text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(path + ".tmp", path, true);
    }

    private static bool HasPreprocessingProgress(string output, DateTimeOffset createdAt, SimulationTool tool)
    {
        // Only current-run native preprocessing records establish start; arbitrary output and headers do not.
        foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            // PowerDC also writes unprefixed progress to the new, run-specific output log.
            if (tool == SimulationTool.PowerDC && IsPowerDcProgress(line)) return true;
            var message = CurrentLogMessage(line, createdAt);
            if (tool == SimulationTool.PowerDC && IsPowerDcProgress(message)) return true;
            if (message is "Arranging Layout ..." or "Arranging Circuits ..." or
                "Processing Layout ..." or "Processing Circuits ..." or
                "Arranging Layout - Shapes" or "Arranging Layout - Layers" or "Arranging Layout - Nodes" or
                "Arranging Layout - Vias" or "Arranging Layout - Traces" or "Arranging Layout - Coupled Traces" or
                "Processing On Plane Via Nodes" or "Processing On Plane Wire-bond Nodes" or "Setting Node Property" or
                "Handling Trace-Patch Connections" or "Handling Overlapped Traces" or "Handling Pads" or
                "Handling Trace-Via and Trace-Pad Connections") return true;
        }
        return false;
    }

    private static string? CurrentLogMessage(string line, DateTimeOffset createdAt)
    {
        long earliest = createdAt.UtcTicks - createdAt.UtcTicks % TimeSpan.TicksPerSecond;
        return line.Length >= 24 && line[0] == '[' && line.AsSpan(20, 3).SequenceEqual("]--") &&
            DateTime.TryParseExact(line.AsSpan(1, 19), "yyyy/MM/dd-HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var timestamp) && timestamp.Ticks >= earliest
            ? line[23..].Trim() : null;
    }

    private static string ReadPowerDcLog(JobItem job) => ReadTail(Path.Combine(job.Run!.DirectoryPath,
        "native", Path.GetFileNameWithoutExtension(job.FilePath) + "_SimulationStatus.log"));

    private static (bool Pending, bool Completed) PowerSiProgress(string output, DateTimeOffset createdAt, bool pending)
    {
        // AFS and fitting can finish minutes before PowerSI finishes. Only a complete, current
        // terminal record followed by whitespace or the native separator can release this hold.
        bool terminal = false;
        foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length >= 4 && line.All(c => c == '=')) continue;
            string? message = CurrentLogMessage(line, createdAt);
            if (message == "AFS Finished" || message == "AC-DC Fitting complete" ||
                message?.StartsWith("AC-DC Fitting in progress", StringComparison.Ordinal) == true)
                pending = true;
            terminal = message == "PowerSI simulation completed";
            if (terminal) pending = true;
        }
        bool completed = terminal && output.EndsWith('\n');
        return (pending && !completed, completed);
    }

    private static bool PowerDcIrDropCompleted(string log, DateTimeOffset createdAt)
    {
        if (!log.EndsWith('\n')) return false;
        var lines = log.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return lines.Length >= 2 && CurrentLogMessage(lines[^2], createdAt) == "Saving IR drop result ..." &&
            CurrentLogMessage(lines[^1], createdAt) == "Simulation completed";
    }

    private static bool IsPowerDcProgress(string? line) => line is
        "Arranging data for IR drop analysis ..." or "Geometry processing ..." or
        "Finding overlapped vias ..." or "Generating FEM mesh ...";

    private static string ReadTail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 256 * 1024) stream.Seek(-256 * 1024, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    internal static async Task<CompletionRule?> FindRuleAsync(string spd, IEnumerable<CompletionRule> rules, CancellationToken cancellationToken)
    {
        // SpdPattern matches one metadata line; an overlong line or an uncertain match rejects rule selection.
        const int maxLineCharacters = 1024 * 1024;
        var candidates = rules.Where(r => !string.IsNullOrWhiteSpace(r.SpdPattern) && !string.IsNullOrWhiteSpace(r.StartedPattern) && !string.IsNullOrWhiteSpace(r.CompletedPattern)).ToArray();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidates.Length == 0) return null;
            var patterns = candidates.Select(rule => new Regex(rule.SpdPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))).ToArray();
            var matched = new HashSet<int>();
            await using var stream = new FileStream(spd, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var buffer = new char[8192];
            var line = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
            {
                int offset = 0;
                while (offset < count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int newline = Array.IndexOf(buffer, '\n', offset, count - offset);
                    int length = (newline < 0 ? count : newline) - offset;
                    if (line.Length + length > maxLineCharacters) return null;
                    line.Append(buffer, offset, length);
                    if (newline < 0) break;
                    MatchLine();
                    if (matched.Count > 1) return null;
                    line.Clear();
                    offset = newline + 1;
                }
            }
            if (line.Length > 0) MatchLine();
            return matched.Count == 1 ? candidates[matched.Single()] : null;

            void MatchLine()
            {
                string text = line.ToString().TrimEnd('\r');
                for (int i = 0; i < patterns.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!matched.Contains(i) && patterns[i].IsMatch(text)) matched.Add(i);
                    if (matched.Count > 1) return;
                }
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static void InvalidateCompletion(RunRecord run, EvidenceState state)
    {
        state.Completed = false;
        state.CompletedViaUi = false;
        state.CompletedViaPowerSiLog = false;
        state.CompletedPowerDcLog = null;
        state.CompletionAt = null;
        state.ObservedLog = null;
        if (!string.IsNullOrWhiteSpace(run.DirectoryPath))
        {
            string completionPath = Path.Combine(run.DirectoryPath, "completion.txt");
            if (File.Exists(completionPath)) File.Delete(completionPath);
        }
    }

    public static LogEvidence EvaluateLogEvidence(string output, CompletionRule rule, bool previouslyStarted)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(rule.StartedPattern) || string.IsNullOrWhiteSpace(rule.CompletedPattern)) return new(previouslyStarted, false, false, false, false);
            int start = Last(rule.StartedPattern);
            int complete = Last(rule.CompletedPattern);
            int blocked = Last(@"(?i)Simulation\s+is\s+suspended\.|Insufficient memory|license[^\r\n]*(?:waiting|unavailable|denied)|waiting[^\r\n]*license");
            bool started = previouslyStarted || start >= 0;
            return new(started, started && complete >= 0 && complete > start && complete > blocked,
                start >= 0 && start >= complete, blocked >= 0 && blocked >= complete, true);

            int Last(string pattern)
            {
                var matches = Regex.Matches(output, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                return matches.Count == 0 ? -1 : matches[^1].Index;
            }
        }
        catch (ArgumentException) { return new(previouslyStarted, false, false, false, false); }
        catch (RegexMatchTimeoutException) { return new(previouslyStarted, false, false, false, false); }
    }

    private static bool TokenMatches(RunRecord run, string token, string file) =>
        ReadTail(Path.Combine(run.DirectoryPath, file)).Trim().Equals(token + " " + run.Id.ToString("N"), StringComparison.Ordinal);

    private static async Task WriteTokenAsync(RunRecord run, string token, string file, CancellationToken cancellationToken)
    {
        string path = Path.Combine(run.DirectoryPath, file);
        string temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, token + " " + run.Id.ToString("N"), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, true);
    }

    public static string CreateScript(Guid runId, string spdPath, string runDirectory,
        SimulationTool tool = SimulationTool.PowerSI, int threadCount = JobItem.DefaultThreadCount)
    {
        if (!Enum.IsDefined(tool)) throw new ArgumentException("지원하지 않는 실행 프로그램입니다.", nameof(tool));
        SettingsValidator.ValidateThreadCount(threadCount);
        string threads = threadCount.ToString(CultureInfo.InvariantCulture);
        static string Encoded(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        // Both 25.1 GUIs can return an empty Tcl error on exit. Release vwait and verify exit in Windows.
        static string ExitCommand(string failure) => $$$"""
            set ::scheduler_done 1
            if {[catch {sigrity::exit -noSave {!}} message]} {
                if {$message ne ""} {
                    scheduler_error $message
                    scheduler_mark {{{failure}}}
                } else {
                    scheduler_mark {{{(failure == "EXIT_FAILED" ? "EXIT_PENDING" : "CLEANUP_PENDING")}}}
                }
            }
            """;
        string logOptions = tool == SimulationTool.PowerDC
            ? "-caseOutputFolder $::scheduler_dir -OutputFolderTitle {native}"
            : "-runtimeErrorLogName {runtime-errors.log}";
        return $$$"""
            set ::scheduler_id { {{{runId:N}}} }
            set ::scheduler_id [string trim $::scheduler_id]
            set ::scheduler_spd [encoding convertfrom utf-8 [binary decode base64 { {{{Encoded(spdPath)}}} }]]
            set ::scheduler_dir [encoding convertfrom utf-8 [binary decode base64 { {{{Encoded(runDirectory)}}} }]]
            proc scheduler_mark {name} {
                set f [open [file join $::scheduler_dir events.log] a]
                fconfigure $f -encoding utf-8 -translation lf
                puts $f "$::scheduler_id $name"
                close $f
            }
            proc scheduler_error {message} {
                set f [open [file join $::scheduler_dir error.txt] a]
                fconfigure $f -encoding utf-8 -translation lf
                puts $f $message
                close $f
            }
            proc scheduler_poll {} {
                set command ""
                set path [file join $::scheduler_dir control.txt]
                if {[file exists $path]} {
                    set f ""
                    if {[catch {
                        set f [open $path r]
                        set command [string trim [read $f 256]]
                        close $f
                        set f ""
                    }]} {
                        if {$f ne ""} {catch {close $f}}
                        set command ""
                    }
                }
                if {$command eq "SAVE_EXIT $::scheduler_id" && !$::scheduler_rejected} {
                    if {[catch {sigrity::save {!}} message]} {
                        scheduler_error $message
                        scheduler_mark SAVE_FAILED
                        return
                    }
                    {{{(tool == SimulationTool.PowerDC ? """
                    set result [file join $::scheduler_dir powerdc-results.xml]
                    if {[catch {
                        sigrity::save pdcResults $result {!}
                        if {![file exists $result] || [file size $result] == 0} {error "PowerDC result file was not saved."}
                    } message]} {
                        scheduler_error $message
                        scheduler_mark SAVE_FAILED
                        return
                    }
                    """ : "")}}}
                    scheduler_mark SAVED
                    {{{ExitCommand("EXIT_FAILED")}}}
                    return
                }
                if {$command eq "ABORT_NO_SAVE $::scheduler_id" && $::scheduler_rejected} {
                    scheduler_mark EXIT_NO_SAVE_REQUESTED
                    {{{ExitCommand("CLEANUP_FAILED")}}}
                    return
                }
                after 500 scheduler_poll
            }
            scheduler_mark "SCRIPT_PID [pid]"
            set ::scheduler_rejected 0
            if {[catch {
                set step "Could not open SPD: $::scheduler_spd"
                sigrity::open document $::scheduler_spd {!}
                set step "Could not configure log folder: $::scheduler_dir"
                sigrity::update option -caseLogFolder $::scheduler_dir -outputWindowLogName {output.log} {{{logOptions}}} {!}
                set step "Could not set simulation threads to {{{threads}}}:"
                sigrity::update HybridComputerResource -smt 0 -local -cn localhost -cpus {{{threads}}} -dp_solver false {!}
                scheduler_mark OPENED
            } message]} {
                set ::scheduler_rejected 1
                scheduler_error "$step $message"
                scheduler_mark START_REJECTED
            }
            if {!$::scheduler_rejected} {
                scheduler_mark BEGIN_REQUESTED
                if {[catch {sigrity::begin simulation {!}} message]} {
                    scheduler_error $message
                    scheduler_mark BEGIN_FAILED
                } else {scheduler_mark BEGIN_RETURNED}
            }
            after 500 scheduler_poll
            vwait ::scheduler_done
            """;
    }
}
