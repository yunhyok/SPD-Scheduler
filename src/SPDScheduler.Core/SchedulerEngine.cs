namespace SPDScheduler.Core;

public sealed class SchedulerEngine
{
    private readonly QueueStore _store;
    private readonly IPowerSiRunner _runner;
    private readonly IProcessProbe _probe;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _tick = new(1, 1);
    private readonly IdleGate _gate = new();
    private readonly HashSet<Guid> _resolved = [];
    private bool _initialized;
    private bool _persistenceFailed;
    private Task<ProcessSnapshot>? _capture;
    private ProcessSnapshot? _monitoringSnapshot;
    private string? _ownedObservationDetail;
    public QueueDocument Document { get; private set; } = new();
    public IReadOnlyList<JobItem> Jobs => Document.Jobs;
    public AppSettings Settings => Document.Settings;
    public bool IsArmed { get; private set; }
    public string StatusText { get; private set; } = "일시정지 · 목록을 확인한 뒤 시작하세요.";
    public string MonitoringDetails => Jobs.Any(IsActive) ? OwnedMonitoringDetails() : _gate.Details;
    public DateTimeOffset? LastCheckedAt { get; private set; }
    public event EventHandler? Changed;

    public SchedulerEngine(QueueStore store, IPowerSiRunner runner, IProcessProbe probe, TimeProvider? clock = null)
    {
        _store = store; _runner = runner; _probe = probe; _clock = clock ?? TimeProvider.System;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_initialized) return Task.CompletedTask;
        Document = _store.Load();
        IsArmed = false;
        foreach (var job in Jobs.Where(IsActive))
        {
            if (job.Run?.Process is null)
            {
                job.Status = JobStatus.NeedsAttention;
                job.LastError = "이전 실행의 PID가 기록되지 않았습니다. 프로세스를 확인한 후 건너뛰기 또는 재시도하세요.";
            }
        }
        _initialized = true;
        Save();
        return Task.CompletedTask;
    }

    public IReadOnlyList<string> AddFiles(IEnumerable<string> paths)
    {
        var rejected = new List<string>();
        var added = new List<JobItem>();
        var occupied = Jobs.Where(j => j.Tool == SimulationTool.PowerSI && (j.Status == JobStatus.Queued || IsActive(j)))
            .Select(j => j.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var order = Jobs.Count == 0 ? 0 : Jobs.Max(j => j.Order) + 1;
        foreach (var path in paths)
        {
            try
            {
                var fullPath = Path.GetFullPath(path);
                if (!string.Equals(Path.GetExtension(fullPath), ".spd", StringComparison.OrdinalIgnoreCase))
                { rejected.Add(path + " (.spd 파일만 등록 가능)"); continue; }
                if (!File.Exists(fullPath))
                { rejected.Add(path + " (파일이 없거나 접근할 수 없음)"); continue; }
                if (!occupied.Add(fullPath))
                { rejected.Add(path + " (이미 대기/실행 중)"); continue; }
                added.Add(new JobItem { FilePath = fullPath, Order = order++ });
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            { rejected.Add(path + " (" + ex.Message + ")"); }
        }
        if (added.Count == 0) return rejected;
        int first = Jobs.Count;
        Document.Jobs.AddRange(added);
        try { Save(); }
        catch { Document.Jobs.RemoveRange(first, added.Count); throw; }
        return rejected;
    }

    public void Remove(Guid id)
    {
        var job = Get(id);
        if (IsActive(job)) throw new InvalidOperationException("실행 상태가 정리되지 않은 작업은 삭제할 수 없습니다.");
        int index = Document.Jobs.IndexOf(job);
        Document.Jobs.RemoveAt(index);
        try { Save(); }
        catch { Document.Jobs.Insert(index, job); throw; }
    }

    public void ResolveManually(Guid id, Guid? expectedRunId, bool remove)
    {
        if (!_tick.Wait(0)) throw new InvalidOperationException("상태 확인 중입니다. 확인이 끝난 뒤 다시 시도하세요.");
        try
        {
            var job = Get(id);
            if (job.Status is not (JobStatus.Running or JobStatus.NeedsAttention or JobStatus.Failed) || job.Run?.Id != expectedRunId)
                throw new InvalidOperationException("작업 상태가 변경되었습니다. 목록을 다시 확인한 뒤 수동 정리하세요.");
            IsArmed = false;
            _gate.Reset();
            _resolved.Remove(id);
            string action = remove ? "목록에서 제거" : "완료 처리";
            _store.AppendLog($"사용자 수동 정리 요청 · {action} · 이전 상태: {job.Status} · 실행 ID: {job.Run?.Id.ToString() ?? "없음"} · " +
                $"PID: {job.Run?.Process?.Pid.ToString() ?? "없음"} · 이전 오류: {job.LastError ?? "없음"} · 시뮬레이션 명령 없음", id);
            var previousStatus = job.Status;
            var previousFinishedAt = job.FinishedAt;
            bool previousManual = job.CompletedManually;
            int index = Document.Jobs.IndexOf(job);
            if (remove) Document.Jobs.RemoveAt(index);
            else
            {
                job.Status = JobStatus.Completed;
                job.CompletedManually = true;
                job.FinishedAt = _clock.GetUtcNow();
            }
            StatusText = "수동 정리 · " + action + " · 후속 작업은 시작을 누르면 진행합니다.";
            try { Save(); }
            catch
            {
                if (remove) Document.Jobs.Insert(index, job);
                else
                {
                    job.Status = previousStatus;
                    job.CompletedManually = previousManual;
                    job.FinishedAt = previousFinishedAt;
                }
                throw;
            }
        }
        finally { _tick.Release(); }
    }

    public void SetSchedule(Guid id, DateTimeOffset? scheduledAt)
    {
        var job = Get(id);
        if (job.Status != JobStatus.Queued) throw new InvalidOperationException("대기 작업만 예약을 변경할 수 있습니다.");
        var previousAt = job.ScheduledAt;
        var previousZone = job.ScheduleTimeZone;
        job.ScheduledAt = scheduledAt;
        job.ScheduleTimeZone = scheduledAt.HasValue ? TimeZoneInfo.Local.Id : null;
        try { Save(); }
        catch
        {
            job.ScheduledAt = previousAt;
            job.ScheduleTimeZone = previousZone;
            throw;
        }
    }

    public bool MoveQueued(Guid id, int direction)
    {
        if (direction == 0) return false;
        int step = direction < 0 ? -1 : 1;
        if (!_tick.Wait(0)) throw new InvalidOperationException("상태 확인 중입니다. 확인이 끝난 뒤 순서를 변경하세요.");
        try
        {
            var job = Get(id);
            if (job.Status != JobStatus.Queued) throw new InvalidOperationException("대기 작업만 순서를 변경할 수 있습니다.");
            int index = Document.Jobs.IndexOf(job);
            int targetIndex = index + step;
            while (targetIndex >= 0 && targetIndex < Document.Jobs.Count && Document.Jobs[targetIndex].Status != JobStatus.Queued)
                targetIndex += step;
            if (targetIndex < 0 || targetIndex >= Document.Jobs.Count) return false;
            var neighbor = Document.Jobs[targetIndex];
            long previousJobOrder = job.Order;
            long previousNeighborOrder = neighbor.Order;
            Document.Jobs[index] = neighbor;
            Document.Jobs[targetIndex] = job;
            if (job.Order != neighbor.Order)
                (job.Order, neighbor.Order) = (neighbor.Order, job.Order);
            else if (step < 0)
                neighbor.Order = job.Order + 1;
            else
                job.Order = neighbor.Order + 1;
            try { Save(); return true; }
            catch
            {
                Document.Jobs[index] = job;
                Document.Jobs[targetIndex] = neighbor;
                job.Order = previousJobOrder;
                neighbor.Order = previousNeighborOrder;
                throw;
            }
        }
        finally { _tick.Release(); }
    }

    public void SetTool(Guid id, SimulationTool tool)
    {
        if (!Enum.IsDefined(tool)) throw new ArgumentException("시뮬레이션 도구가 유효하지 않습니다.", nameof(tool));
        if (!_tick.Wait(0)) throw new InvalidOperationException("상태 확인 중입니다. 확인이 끝난 뒤 다시 시도하세요.");
        try
        {
            var job = Get(id);
            if (job.Status != JobStatus.Queued) throw new InvalidOperationException("대기 작업만 시뮬레이션 도구를 변경할 수 있습니다.");
            if (Jobs.Any(other => other.Id != id && other.Tool == tool && (other.Status == JobStatus.Queued || IsActive(other)) &&
                string.Equals(other.FilePath, job.FilePath, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("같은 SPD와 시뮬레이션 도구가 이미 대기/실행 중입니다.");
            var previous = job.Tool;
            job.Tool = tool;
            _gate.Reset();
            try { Save(); }
            catch { job.Tool = previous; throw; }
        }
        finally { _tick.Release(); }
    }

    public void SetThreadCount(Guid id, int threadCount)
    {
        SettingsValidator.ValidateThreadCount(threadCount);
        if (!_tick.Wait(0)) throw new InvalidOperationException("상태 확인 중입니다. 확인이 끝난 뒤 다시 시도하세요.");
        try
        {
            var job = Get(id);
            if (job.Status != JobStatus.Queued) throw new InvalidOperationException("대기 작업만 스레드 수를 변경할 수 있습니다.");
            var previous = job.ThreadCount;
            job.ThreadCount = threadCount;
            _gate.Reset();
            try { Save(); }
            catch { job.ThreadCount = previous; throw; }
        }
        finally { _tick.Release(); }
    }

    public void Retry(Guid id)
    {
        var job = Get(id);
        EnsureResolved(job);
        if (Jobs.Any(other => other.Id != id && other.Tool == job.Tool && (other.Status == JobStatus.Queued || IsActive(other)) &&
            string.Equals(other.FilePath, job.FilePath, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("같은 SPD와 시뮬레이션 도구가 이미 대기/실행 중입니다.");
        var previousStatus = job.Status;
        var previousRun = job.Run;
        bool previousManual = job.CompletedManually;
        var previousError = job.LastError;
        var previousFinishedAt = job.FinishedAt;
        bool wasResolved = _resolved.Contains(id);
        job.Status = JobStatus.Queued;
        job.Run = null;
        job.CompletedManually = false;
        job.LastError = null;
        job.FinishedAt = null;
        _resolved.Remove(id);
        try { Save(); }
        catch
        {
            job.Status = previousStatus;
            job.Run = previousRun;
            job.CompletedManually = previousManual;
            job.LastError = previousError;
            job.FinishedAt = previousFinishedAt;
            if (wasResolved) _resolved.Add(id);
            throw;
        }
        _store.AppendLog("사용자가 재시도를 요청했습니다.", id);
    }

    public void Skip(Guid id)
    {
        var job = Get(id);
        EnsureResolved(job);
        var previousStatus = job.Status;
        var previousError = job.LastError;
        var previousFinishedAt = job.FinishedAt;
        job.Status = JobStatus.Failed;
        job.LastError = "사용자가 건너뛰었습니다.";
        job.FinishedAt = _clock.GetUtcNow();
        try { Save(); }
        catch
        {
            job.Status = previousStatus;
            job.LastError = previousError;
            job.FinishedAt = previousFinishedAt;
            throw;
        }
        _store.AppendLog(job.LastError, id);
    }

    private void EnsureResolved(JobItem job)
    {
        if (job.Status is not (JobStatus.Failed or JobStatus.NeedsAttention))
            throw new InvalidOperationException("실패 또는 확인 필요 작업만 재시도/건너뛰기 할 수 있습니다.");
        if (job.Status == JobStatus.NeedsAttention && !_resolved.Contains(job.Id))
            throw new InvalidOperationException("관련 시뮬레이션이 종료되었는지 확인되지 않았습니다. PowerSI/PowerDC를 직접 확인하고 잠시 기다리세요.");
    }

    public void Start()
    {
        SettingsValidator.Validate(Settings);
        if (Jobs.Any(j => j.Status == JobStatus.NeedsAttention))
            throw new InvalidOperationException("확인 필요 작업을 먼저 정리하세요.");
        try
        {
            foreach (var tool in Jobs.Where(job => job.Status == JobStatus.Queued).Select(job => job.Tool)
                .Distinct().DefaultIfEmpty(Jobs.FirstOrDefault(IsActive)?.Tool ?? SimulationTool.PowerSI))
                _runner.ValidateConfiguration(Settings, tool);
        }
        catch (Exception ex)
        {
            IsArmed = false;
            StatusText = "실행 설정 확인 필요 · " + ex.Message;
            Changed?.Invoke(this, EventArgs.Empty);
            throw;
        }
        Save();
        _persistenceFailed = false;
        IsArmed = true;
        StatusText = "자동 진행 활성화 · PowerSI/PowerDC 상태를 확인합니다.";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Pause()
    {
        IsArmed = false;
        StatusText = "일시정지 · 현재 시뮬레이션은 계속 진행합니다.";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateSettings(AppSettings settings)
    {
        SettingsValidator.Validate(settings);
        if (Jobs.Any(IsActive)) throw new InvalidOperationException("실행 중인 작업을 정리한 뒤 설정을 변경하세요.");
        var previous = Document.Settings;
        Document.Settings = settings;
        try { Save(); }
        catch
        {
            Document.Settings = previous;
            throw;
        }
        _gate.Reset();
    }

    public void Save()
    {
        const string failure = "목록 저장 실패 · 디스크와 접근 권한을 확인하세요.";
        try { _store.Save(Document); }
        catch
        {
            IsArmed = false;
            _persistenceFailed = true;
            StatusText = failure;
            throw;
        }
        if (_persistenceFailed && StatusText == failure)
            StatusText = "목록 저장 완료 · 자동 진행을 재개하려면 시작을 누르세요.";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<ProcessSnapshot> CaptureAsync(CancellationToken stopping, CancellationToken interrupt)
    {
        // Native counters can ignore cancellation. Never reuse a late result or stack more reads behind it.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping, interrupt);
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        if (_capture is not { IsCompleted: false })
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            _capture = Task.Run(() => _probe.CaptureAsync(token), token);
            try
            {
                var snapshot = await _capture.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                return snapshot;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                stopping.ThrowIfCancellationRequested();
                interrupt.ThrowIfCancellationRequested();
            }
        }
        return new ProcessSnapshot(_clock.GetUtcNow(), [], false, "상태 조회 지연 · 다음 확인 때 다시 시도합니다.",
            DiskActivePercent: double.NaN);
    }

    public async Task TickAsync(CancellationToken cancellationToken = default, CancellationToken interruptObservation = default)
    {
        if (!await _tick.WaitAsync(0, cancellationToken)) return;
        try
        {
            if (!_initialized) await InitializeAsync(cancellationToken);
            if (_persistenceFailed) return;
            var snapshot = await CaptureAsync(cancellationToken, interruptObservation);
            string? previousError = _monitoringSnapshot?.Error;
            _monitoringSnapshot = snapshot;
            _ownedObservationDetail = null;
            LastCheckedAt = _clock.GetUtcNow();
            RefreshResolved(snapshot);
            var active = Jobs.Where(IsActive).ToArray();
            if (active.Length > 1)
            {
                foreach (var item in active) Attention(item, "여러 미정리 실행이 있습니다. PowerSI/PowerDC를 확인하세요.");
                Save();
                return;
            }
            if (active.Length == 1)
            {
                await MonitorAsync(active[0], snapshot, cancellationToken);
                Save();
                return;
            }
            if (!IsArmed)
            {
                if (!snapshot.Complete && !string.IsNullOrEmpty(snapshot.Error)) StatusText = snapshot.Error;
                else if (snapshot.Complete && StatusText == previousError) StatusText = "일시 중지 · 상태 확인 완료";
                return;
            }
            var now = _clock.GetUtcNow();
            var next = Jobs.Where(j => j.Status == JobStatus.Queued && (!j.ScheduledAt.HasValue || j.ScheduledAt <= now))
                .OrderBy(j => j.ScheduledAt.HasValue ? 0 : 1)
                .ThenBy(j => j.ScheduledAt ?? DateTimeOffset.MaxValue).ThenBy(j => j.Order).FirstOrDefault();
            if (next is null)
            {
                int failures = Jobs.Count(j => j.Status == JobStatus.Failed);
                StatusText = Jobs.Any(j => j.Status == JobStatus.Queued) ? "예약 시간 대기 중" :
                    failures > 0 ? $"대기 작업 없음 · 실패 {failures}건 · 실패 상태를 더블클릭하면 원인을 볼 수 있습니다." : "목록 완료 · 새 파일을 추가할 수 있습니다.";
                return;
            }
            var decision = _gate.Evaluate(snapshot, Settings);
            StatusText = decision.Reason;
            if (!decision.CanStart) return;
            if (!File.Exists(next.FilePath))
            {
                Finish(next, false, "SPD 파일이 없거나 접근할 수 없습니다.");
                Save();
                return;
            }
            // Repeat the process snapshot immediately before crossing the launch boundary.
            var finalSnapshot = await CaptureAsync(cancellationToken, interruptObservation);
            _monitoringSnapshot = finalSnapshot;
            LastCheckedAt = _clock.GetUtcNow();
            if (!IsArmed || !Document.Jobs.Contains(next) || next.Status != JobStatus.Queued ||
                (next.ScheduledAt.HasValue && next.ScheduledAt > _clock.GetUtcNow())) return;
            var finalDecision = _gate.Confirm(finalSnapshot, Settings);
            if (!finalDecision.CanStart)
            {
                _gate.Reset();
                StatusText = finalDecision.Reason;
                return;
            }
            // Recheck shared configuration before consuming a queued job or creating its run record.
            _runner.ValidateConfiguration(Settings, next.Tool);
            cancellationToken.ThrowIfCancellationRequested();
            interruptObservation.ThrowIfCancellationRequested();
            next.Run = new RunRecord { CreatedAt = now };
            next.Run.DirectoryPath = Path.Combine(_store.DataDirectory, "runs", next.Run.Id.ToString("N"));
            next.Status = JobStatus.Starting;
            next.LastError = null;
            Save();
            _store.AppendLog("시작 준비 · " + decision.Reason, next.Id);
            try
            {
                next.Run.Process = await _runner.LaunchAsync(next, Settings, cancellationToken);
                _ownedObservationDetail = $"{next.Tool} 실행 확인 · PID {next.Run.Process.Pid} · 첫 해석 상태 확인 대기";
                Save();
                StatusText = next.Tool + " 시작 확인 중 · " + next.FileName;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (next.Run.Process is null && next.Run.FailureReason is null) Finish(next, false, "실행 실패: " + ex.Message);
                else Attention(next, "프로세스 생성 후 오류가 발생했습니다: " + ex.Message);
                Save();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || interruptObservation.IsCancellationRequested)
        {
            _gate.Reset();
        }
        catch (Exception ex)
        {
            IsArmed = false;
            StatusText = "확인 필요 · " + ex.Message;
            try { _store.AppendLog(StatusText); } catch (IOException) { }
        }
        finally
        {
            _tick.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task MonitorAsync(JobItem job, ProcessSnapshot snapshot, CancellationToken cancellationToken)
    {
        var run = job.Run;
        if (run?.Process is null)
        {
            Attention(job, job.LastError ?? "실행 PID가 없어 자동 복구할 수 없습니다.");
            return;
        }
        _resolved.Remove(job.Id);
        var disk = _gate.CheckDisk(snapshot, Settings);
        if (!snapshot.Complete)
        {
            StatusText = job.Tool + " 관측 대기 · " + (snapshot.Error ?? "정보 부족");
            return;
        }
        if (run.FailureReason is not null)
        {
            await CleanupAsync(job, snapshot, cancellationToken);
            return;
        }
        var observation = await _runner.InspectAsync(job, Settings, snapshot, cancellationToken);
        _ownedObservationDetail = observation.Detail;
        if (observation.SaveConfirmed) run.SaveConfirmedAt ??= _clock.GetUtcNow();
        if (!observation.ProcessAlive) _resolved.Add(job.Id);
        StatusText = observation.Detail;
        switch (observation.Stage)
        {
            case RunStage.ObservationPending:
                if (job.LastError != observation.Detail) _store.AppendLog(observation.Detail, job.Id);
                job.LastError = observation.Detail;
                break;
            case RunStage.Starting:
                if (_clock.GetUtcNow() - run.CreatedAt >= TimeSpan.FromMinutes(Settings.StartTimeoutMinutes))
                    Attention(job, "시작 확인 시간이 지났습니다. 현재 작업의 시작 상태를 계속 재확인하며 후속 작업은 대기합니다. 계산/라이선스/로그 상태를 직접 확인하세요. " + observation.Detail, pauseQueue: false);
                break;
            case RunStage.CompletionUnconfirmed:
                Attention(job, observation.Detail, pauseQueue: false);
                break;
            case RunStage.Running:
                run.StartedObserved = true;
                job.Status = JobStatus.Running;
                job.LastError = null;
                break;
            case RunStage.ReadyToSave:
                if (!disk.CanStart)
                {
                    StatusText = _ownedObservationDetail = "완료 신호 확인 · " + disk.Reason;
                    break;
                }
                job.Status = JobStatus.Saving;
                job.LastError = null;
                if (!run.SaveRequested)
                {
                    run.SaveRequested = true;
                    Save();
                }
                // Token writing is idempotent, including a crash between persist and delivery.
                try { await _runner.RequestSaveAndExitAsync(job, cancellationToken); }
                catch (CompletionChangedException ex)
                {
                    run.SaveRequested = false;
                    job.Status = JobStatus.Running;
                    StatusText = _ownedObservationDetail = ex.Message;
                }
                break;
            case RunStage.Saving:
                if (observation.SaveConfirmed && _clock.GetUtcNow() - run.SaveConfirmedAt >= TimeSpan.FromMinutes(2))
                {
                    Attention(job, observation.Detail + " · 종료 여부를 계속 확인합니다. 작업 상세에서 실행 정보를 확인하세요.", pauseQueue: false);
                    break;
                }
                job.Status = JobStatus.Saving;
                job.LastError = null;
                break;
            case RunStage.Succeeded:
                if (observation.ProcessAlive) Attention(job, "저장 후 시뮬레이션/solver 종료가 확인되지 않았습니다.");
                else if (!disk.CanStart)
                {
                    job.Status = JobStatus.Saving;
                    job.LastError = null;
                    StatusText = _ownedObservationDetail = "저장·종료 확인 · " + disk.Reason;
                }
                else Finish(job, true, observation.Detail);
                break;
            case RunStage.StartFailed:
            case RunStage.RuntimeFailed:
                run.FailureReason = observation.Detail;
                run.CleanupRequestedAt = _clock.GetUtcNow();
                Save();
                await CleanupAsync(job, snapshot, cancellationToken);
                break;
            case RunStage.SaveFailed:
                Attention(job, "저장 실패 · " + observation.Detail);
                break;
            case RunStage.Unknown:
                Attention(job, observation.Detail);
                break;
        }
    }

    private async Task CleanupAsync(JobItem job, ProcessSnapshot snapshot, CancellationToken cancellationToken)
    {
        var result = await _runner.CloseFailedRunAsync(job, snapshot, cancellationToken);
        _ownedObservationDetail = result.Detail;
        if (result.State != CleanupState.Closed) _resolved.Remove(job.Id);
        StatusText = result.Detail;
        if (result.State == CleanupState.Closed)
            Finish(job, false, job.Run!.FailureReason ?? result.Detail);
        else if (result.State == CleanupState.Unsafe ||
                 _clock.GetUtcNow() - (job.Run!.CleanupRequestedAt ?? _clock.GetUtcNow()) > TimeSpan.FromSeconds(30))
            Attention(job, "실패 작업 정리 확인 필요 · " + result.Detail);
    }

    private void RefreshResolved(ProcessSnapshot snapshot)
    {
        _resolved.Clear();
        if (!snapshot.Complete || snapshot.Processes.Any(p => !p.Accessible)) return;
        foreach (var job in Jobs.Where(j => j.Status == JobStatus.NeedsAttention))
        {
            if (job.Run?.Process is null)
            {
                if (snapshot.Processes.Count == 0) _resolved.Add(job.Id);
            }
            else if (!snapshot.Processes.Any(p => p.Identity == job.Run.Process || job.Run.Children.Contains(p.Identity)))
                _resolved.Add(job.Id);
        }
    }

    private void Attention(JobItem job, string detail, bool pauseQueue = true)
    {
        if (job.Status != JobStatus.NeedsAttention || job.LastError != detail) _store.AppendLog(detail, job.Id);
        job.Status = JobStatus.NeedsAttention;
        job.LastError = detail;
        if (pauseQueue) IsArmed = false;
        StatusText = "확인 필요 · " + detail;
    }

    private string OwnedMonitoringDetails()
    {
        var snapshot = _monitoringSnapshot;
        var lines = new List<string>
        {
            snapshot is null ? "현재 실행 감시 · 아직 프로세스 관측 없음" :
                $"현재 실행 감시 · 측정: {snapshot.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}",
            snapshot is null ? "" : snapshot.Complete ? "프로세스 관측 완료" : "관측 불완전: " + (snapshot.Error ?? "정보 부족"),
            snapshot is null ? "" : IdleGate.DiskDetails(snapshot),
            "현재 실행 관측: " + (_ownedObservationDetail ?? "이번 측정에서 실행 상태를 확인하지 못했습니다.")
        };
        foreach (var job in Jobs.Where(IsActive))
        {
            lines.Add($"실행 ID: {job.Run?.Id.ToString() ?? "없음"} · 작업 상태: {job.Status} · PID: {job.Run?.Process?.Pid.ToString() ?? "없음"}");
            if (job.Run is not { } run) continue;
            if (run.SaveConfirmedAt is { } saved) lines.Add($"저장 확인: {saved.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} · 프로세스 종료와 디스크 상태 확인 중");
            var identities = run.Children.ToHashSet();
            if (run.Process is not null) identities.Add(run.Process);
            foreach (var identity in identities.OrderBy(identity => identity.Pid))
            {
                var sample = snapshot?.Processes.FirstOrDefault(process => process.Identity == identity);
                if (snapshot != null && identity.StartedAt > snapshot.CapturedAt)
                {
                    lines.Add($"PID {identity.Pid} · {Path.GetFileName(identity.ImagePath)} · 직전 측정 후 시작됨");
                    continue;
                }
                string role = identity == run.Process ? "실행" : "하위";
                lines.Add(sample is null ? $"{role} PID {identity.Pid} · 이번 관측에 없음{(snapshot?.Complete == true ? "" : " (종료 여부 확인 불가)")}" :
                    $"{role} PID {identity.Pid} · {Path.GetFileName(identity.ImagePath)} · 부모 PID {sample.ParentPid} · 시작 {identity.StartedAt.ToLocalTime():MM-dd HH:mm:ss} · 상태 {sample.Signal} · 접근 {(sample.Accessible ? "가능" : "불가")}\r\n  근거: {sample.Evidence ?? "없음"}");
            }
            if (snapshot != null)
                foreach (var other in snapshot.Processes.Where(p => p.Identity.IsSimulationGui && !identities.Contains(p.Identity)))
                    lines.Add($"다른 창 PID {other.Identity.Pid} · {Path.GetFileName(other.Identity.ImagePath)} · 부모 PID {other.ParentPid} · 상태 {other.Signal} · 이 작업의 제어 대상에서 제외");
        }
        return string.Join("\r\n", lines);
    }

    private void Finish(JobItem job, bool success, string detail)
    {
        job.Status = success ? JobStatus.Completed : JobStatus.Failed;
        job.LastError = success ? null : detail;
        job.FinishedAt = _clock.GetUtcNow();
        _store.AppendLog((success ? "완료 · " : "실패 · ") + detail, job.Id);
        _gate.Reset();
        StatusText = (success ? "완료 · " : "실패 · ") + job.FileName;
    }

    private JobItem Get(Guid id) => Jobs.FirstOrDefault(j => j.Id == id) ?? throw new ArgumentException("작업을 찾을 수 없습니다.");
    private static bool IsActive(JobItem job) => job.Status is JobStatus.Starting or JobStatus.Running or JobStatus.Saving or JobStatus.NeedsAttention;
}
