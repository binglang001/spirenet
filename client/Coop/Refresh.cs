using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SpireMultiplayerNet.Coop;

public enum RefreshPhase { Active, Transient, Settled, Revoked }
public enum RefreshResultKind { Advice, TimeoutAlternative, HumanDeclined, Cancelled }

public readonly record struct RefreshAction(int Id, bool Enabled = true);

/// <summary>后台规则任务只接收本席不可变快照，不读取会变化的共享状态。</summary>
public sealed record RefreshSnapshot
{
    public Guid RunId { get; }
    public int Seat { get; }
    public AdviceScene Scene { get; }
    public long ObservationRevision { get; }
    public long PermissionRevision { get; }
    public IReadOnlyList<RefreshAction> LegalActions { get; }
    public bool Alive { get; }
    public RefreshPhase Phase { get; }

    public RefreshSnapshot(Guid runId, int seat, AdviceScene scene, long observationRevision,
        long permissionRevision, IReadOnlyList<RefreshAction> legalActions, bool alive = true,
        RefreshPhase phase = RefreshPhase.Active)
    {
        ArgumentNullException.ThrowIfNull(legalActions);
        RunId = runId;
        Seat = seat;
        Scene = scene;
        ObservationRevision = observationRevision;
        PermissionRevision = permissionRevision;
        LegalActions = Array.AsReadOnly(legalActions.ToArray());
        Alive = alive;
        Phase = phase;
    }

    public bool IsValidFor(Guid runId, int seat) =>
        RunId == runId && Seat == seat && Scene.Number >= 0 && Scene.Turn >= 0 &&
        Enum.IsDefined(Scene.Kind) && Enum.IsDefined(Phase) &&
        ObservationRevision >= 0 && PermissionRevision >= 0 && LegalActions != null &&
        LegalActions.All(action => action.Id >= 0) &&
        LegalActions.Select(action => action.Id).Distinct().Count() == LegalActions.Count;

    public bool SameState(RefreshSnapshot other) =>
        RunId == other.RunId && Seat == other.Seat && Scene == other.Scene &&
        ObservationRevision == other.ObservationRevision && PermissionRevision == other.PermissionRevision &&
        Alive == other.Alive && Phase == other.Phase &&
        LegalActions.SequenceEqual(other.LegalActions);
}

public sealed record RefreshResult(
    Guid RequestId,
    RefreshResultKind Kind,
    RefreshAction? Action,
    RefreshSnapshot Snapshot,
    long AtMilliseconds,
    bool EndsTurn = false,
    bool StrategySample = true);

public sealed class RefreshRequest : IDisposable
{
    internal readonly CancellationTokenSource Cancellation;
    internal RefreshRequest(Guid requestId, RefreshSnapshot snapshot, long created, long deadline,
        Task<RefreshAction?> task, CancellationTokenSource cancellation)
    {
        RequestId = requestId;
        Snapshot = snapshot;
        CreatedAtMilliseconds = created;
        DeadlineMilliseconds = deadline;
        RuleTask = task;
        Cancellation = cancellation;
    }

    public Guid RequestId { get; }
    public RefreshSnapshot Snapshot { get; }
    public long CreatedAtMilliseconds { get; }
    public long DeadlineMilliseconds { get; }
    public Task<RefreshAction?> RuleTask { get; }
    public bool IsCancelled => Cancellation.IsCancellationRequested;

    public void Dispose() => Cancellation.Dispose();
}

/// <summary>管理一个本席的异步刷新。输出必须再次通过当前快照核对。</summary>
public sealed class RefreshSession : IDisposable
{
    private readonly Guid _runId;
    private readonly int _seat;
    private readonly Func<RefreshSnapshot, CancellationToken, Task<RefreshAction?>> _rule;
    private RefreshSnapshot? _current;
    private RefreshRequest? _active;
    private RefreshSnapshot? _lastCompleted;
    private bool _disposed;
    private long _lastNow = -1;
    private readonly object _sync = new();

    public RefreshSession(Guid runId, int seat,
        Func<RefreshSnapshot, CancellationToken, Task<RefreshAction?>> rule)
    {
        if (runId == Guid.Empty || seat < 0) throw new ArgumentOutOfRangeException(nameof(seat));
        _runId = runId;
        _seat = seat;
        _rule = rule ?? throw new ArgumentNullException(nameof(rule));
    }

    public RefreshSnapshot? Current { get { lock (_sync) return _current; } }
    public RefreshRequest? Active { get { lock (_sync) return _active; } }

    public bool Update(RefreshSnapshot snapshot)
    {
        lock (_sync)
        {
            if (_disposed || !snapshot.IsValidFor(_runId, _seat)) return false;
            if (_current is { } prior && IsOlder(snapshot, prior)) return false;
            bool changed = _current is not { } old || !old.SameState(snapshot);
            _current = snapshot;
            if (changed && _active is { } active && !active.Snapshot.SameState(snapshot)) CancelActive();
            if (snapshot.Phase is RefreshPhase.Settled or RefreshPhase.Revoked || !snapshot.Alive)
            {
                CancelActive();
                _lastCompleted = null;
            }
            return true;
        }
    }

    public RefreshRequest? Queue(RefreshSnapshot snapshot, long nowMilliseconds, long waitMilliseconds)
    {
        lock (_sync)
        {
            if (!AcceptTime(nowMilliseconds) || _disposed || waitMilliseconds <= 0 || !Update(snapshot) ||
                !snapshot.Alive || snapshot.Phase is RefreshPhase.Settled or RefreshPhase.Revoked ||
                snapshot.LegalActions.All(action => !action.Enabled)) return null;
            if (_active is { } active)
                return active.Snapshot.SameState(snapshot) ? active : null;
            if (_lastCompleted is { } completed && completed.SameState(snapshot)) return null;

            CancellationTokenSource cancellation = new();
            Task<RefreshAction?> task;
            try
            {
                task = _rule(snapshot, cancellation.Token) ?? Task.FromResult<RefreshAction?>(null);
            }
            catch (Exception)
            {
                cancellation.Dispose();
                return null;
            }
            if (task.IsCompletedSuccessfully == false) task = ObserveRule(task, cancellation.Token);
            Guid id = Guid.NewGuid();
            RefreshRequest request = new(id, snapshot, nowMilliseconds,
                checked(nowMilliseconds + waitMilliseconds), task, cancellation);
            _active = request;
            return request;
        }
    }

    public bool TryPublish(RefreshRequest request, RefreshAction action,
        RefreshSnapshot current, long nowMilliseconds, out RefreshResult? result)
    {
        lock (_sync)
        {
            result = null;
            if (!AcceptTime(nowMilliseconds) || !CanResolve(request, current, nowMilliseconds) || !action.Enabled ||
                current.LegalActions.All(candidate => candidate.Id != action.Id || !candidate.Enabled)) return false;
            result = new(request.RequestId, RefreshResultKind.Advice, action, current,
                nowMilliseconds, false, true);
            Complete(request, current);
            return true;
        }
    }

    public bool TryTimeout(RefreshRequest request, RefreshSnapshot current,
        long nowMilliseconds, out RefreshResult? result)
    {
        lock (_sync)
        {
            result = null;
            if (!AcceptTime(nowMilliseconds) || !CanResolve(request, current, nowMilliseconds, true) ||
                nowMilliseconds < request.DeadlineMilliseconds) return false;
            RefreshAction? fallback = current.LegalActions.FirstOrDefault(action => action.Enabled);
            if (fallback is null) return false;
            result = new(request.RequestId, RefreshResultKind.TimeoutAlternative, fallback, current,
                nowMilliseconds, false, false);
            Complete(request, current);
            return true;
        }
    }

    /// <summary>真人拒绝只清理待办，不产生策略采样。</summary>
    public bool RecordHumanDecline(RefreshRequest request, RefreshSnapshot current,
        long nowMilliseconds, out RefreshResult? result)
    {
        lock (_sync)
        {
            result = null;
            if (!AcceptTime(nowMilliseconds) || !CanResolve(request, current, nowMilliseconds)) return false;
            result = new(request.RequestId, RefreshResultKind.HumanDeclined, null, current,
                nowMilliseconds, false, false);
            Complete(request, current);
            return true;
        }
    }

    public void Cancel() { lock (_sync) CancelActive(); }

    private bool AcceptTime(long now)
    {
        if (now < 0 || now < _lastNow) return false;
        _lastNow = now;
        return true;
    }

    private bool CanResolve(RefreshRequest request, RefreshSnapshot current, long now, bool allowDeadline = false)
    {
        return !_disposed && now >= 0 && _active == request && !request.IsCancelled &&
            (allowDeadline || now < request.DeadlineMilliseconds) && current.IsValidFor(_runId, _seat) &&
            current.Alive && current.Phase is RefreshPhase.Active or RefreshPhase.Transient &&
            request.Snapshot.SameState(current);
    }

    private void Complete(RefreshRequest request, RefreshSnapshot current)
    {
        if (_active != request) return;
        _lastCompleted = current;
        _active = null;
        request.Cancellation.Cancel();
        request.Cancellation.Dispose();
    }

    private void CancelActive()
    {
        if (_active is not { } request) return;
        _active = null;
        request.Cancellation.Cancel();
        request.Cancellation.Dispose();
    }

    private static bool IsOlder(RefreshSnapshot next, RefreshSnapshot prior) =>
        next.Scene.Number < prior.Scene.Number ||
        next.Scene.Number == prior.Scene.Number && next.Scene.Turn < prior.Scene.Turn ||
        next.Scene == prior.Scene && next.ObservationRevision < prior.ObservationRevision ||
        next.Scene == prior.Scene && next.ObservationRevision == prior.ObservationRevision &&
        next.PermissionRevision < prior.PermissionRevision;

    private static async Task<RefreshAction?> ObserveRule(Task<RefreshAction?> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        catch (Exception) { return null; }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            CancelActive();
            _current = null;
        }
    }
}
