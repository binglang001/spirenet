using System;
using System.Collections.Generic;

namespace SpireMultiplayerNet.Coop;

public enum SharingPreference
{
    Persona,
    Efficient
}

public enum SharingMode
{
    Persona,
    Efficient
}

public enum AdviceCategory
{
    Suggestion,
    PotionRequest,
    DisplayRequest,
    RouteProposal,
    DrawPileNotice
}

public readonly record struct PendingAdvice(int Seat, AdviceCategory Category);

/// <summary>管理本局逐席权限。未经明确许可时不开放对外行为。</summary>
public sealed class CoopSettings
{
    private sealed class SeatPermission
    {
        public bool LocalHandConsent;
        public bool PeerHandConsent;
        public readonly HashSet<AdviceCategory> Send = new();
        public readonly HashSet<AdviceCategory> Receive = new();
    }

    private readonly Dictionary<int, SeatPermission> _seats = new();
    private readonly HashSet<PendingAdvice> _pending = new();
    private Guid _runId;
    private int _localSeat = -1;
    private bool _localNativeDisplayConsent;
    internal event Action<int>? HandRevoked;
    internal event Action? SessionReset;
    internal event Action? AdviceRunEnded;
    internal event Action? AdviceChanged;

    internal bool HasPeer(int seat) => _seats.ContainsKey(seat);
    internal void ReleaseAdvice(PendingAdvice item) => _pending.Remove(item);

    internal bool Matches(Guid runId, int localSeat) => runId == _runId && localSeat == _localSeat;

    internal void ForgetPeerConsent(Guid runId, int localSeat, int peer)
    {
        if (Matches(runId, localSeat) && _seats.TryGetValue(peer, out SeatPermission? permission))
        {
            permission.PeerHandConsent = false;
            _pending.RemoveWhere(item => item.Seat == peer);
        }
    }

    public SharingPreference Preference { get; private set; } = SharingPreference.Persona;
    public bool ExternalAdviceEnabled { get; private set; }
    public bool AutoDisplayEnabled { get; private set; }
    public bool AutoDrawingEnabled { get; private set; }
    public bool IsSilent { get; private set; }
    public bool LocalNativeDisplayConsent => _localNativeDisplayConsent && !IsSilent;
    public bool CanShowLocalAdvice => true;
    public int PendingAdviceCount => _pending.Count;

    public void BeginRun(Guid runId, int localSeat, IEnumerable<int> teammateSeats)
    {
        if (runId == Guid.Empty || localSeat < 0)
            throw new ArgumentOutOfRangeException(nameof(localSeat));
        ArgumentNullException.ThrowIfNull(teammateSeats);

        Dictionary<int, SeatPermission> seats = new();
        foreach (int seat in teammateSeats)
        {
            if (seat < 0 || seat == localSeat || !seats.TryAdd(seat, new SeatPermission()))
                throw new ArgumentOutOfRangeException(nameof(teammateSeats));
        }

        SessionReset?.Invoke();
        AdviceRunEnded?.Invoke();
        _seats.Clear();
        foreach ((int seat, SeatPermission permission) in seats)
            _seats.Add(seat, permission);
        _pending.Clear();
        _runId = runId;
        _localSeat = localSeat;
        Preference = SharingPreference.Persona;
        ExternalAdviceEnabled = false;
        AutoDisplayEnabled = false;
        AutoDrawingEnabled = false;
        IsSilent = false;
        _localNativeDisplayConsent = false;
    }

    public void SetPreference(Guid runId, SharingPreference preference)
    {
        RequireRun(runId);
        if (!Enum.IsDefined(preference))
            throw new ArgumentOutOfRangeException(nameof(preference));
        Preference = preference;
        if (preference == SharingPreference.Persona)
        {
            foreach ((int seat, SeatPermission permission) in _seats)
            {
                permission.LocalHandConsent = false;
                permission.PeerHandConsent = false;
                HandRevoked?.Invoke(seat);
            }
        }
    }

    public void SetExternalAdviceEnabled(Guid runId, bool enabled)
    {
        RequireRun(runId);
        ExternalAdviceEnabled = enabled && !IsSilent;
        if (!ExternalAdviceEnabled)
        {
            _pending.Clear();
            AdviceChanged?.Invoke();
        }
    }

    public void SetAutoDisplayEnabled(Guid runId, bool enabled)
    {
        RequireRun(runId);
        AutoDisplayEnabled = enabled && !IsSilent;
    }

    public void SetAutoDrawingEnabled(Guid runId, bool enabled)
    {
        RequireRun(runId);
        AutoDrawingEnabled = enabled && !IsSilent;
    }

    public void SetLocalNativeDisplayConsent(Guid runId, int localSeat, bool allowed)
    {
        RequireRun(runId);
        if (localSeat != _localSeat)
            throw new ArgumentOutOfRangeException(nameof(localSeat));
        _localNativeDisplayConsent = allowed && !IsSilent;
    }

    public bool CanDisplayNativeCard(Guid runId, int localSeat)
    {
        RequireRun(runId);
        if (localSeat != _localSeat)
            throw new ArgumentOutOfRangeException(nameof(localSeat));
        return _localNativeDisplayConsent && !IsSilent;
    }

    public void SetLocalHandConsent(Guid runId, int seat, bool allowed)
    {
        SeatPermission permission = GetSeat(runId, seat);
        permission.LocalHandConsent = allowed && !IsSilent && Preference == SharingPreference.Efficient;
        if (!permission.LocalHandConsent) HandRevoked?.Invoke(seat);
    }

    public void SetPeerHandConsent(Guid runId, int seat, bool allowed)
    {
        SeatPermission permission = GetSeat(runId, seat);
        permission.PeerHandConsent = allowed && !IsSilent && Preference == SharingPreference.Efficient;
        if (!permission.PeerHandConsent) HandRevoked?.Invoke(seat);
    }

    /// <summary>只判断双方许可。实际输入还需当前代次的有效快照。</summary>
    public SharingMode ActualMode(Guid runId, int seat)
    {
        SeatPermission permission = GetSeat(runId, seat);
        return !IsSilent && Preference == SharingPreference.Efficient
            && permission.LocalHandConsent && permission.PeerHandConsent
            ? SharingMode.Efficient
            : SharingMode.Persona;
    }

    public void SetAdvicePermission(
        Guid runId, int seat, AdviceCategory category, bool allowSend, bool allowReceive)
    {
        SeatPermission permission = GetSeat(runId, seat);
        ValidateCategory(category);
        if (allowSend && !IsSilent)
            permission.Send.Add(category);
        else
        {
            permission.Send.Remove(category);
            _pending.Remove(new PendingAdvice(seat, category));
        }

        if (allowReceive && !IsSilent)
            permission.Receive.Add(category);
        else
            permission.Receive.Remove(category);
        AdviceChanged?.Invoke();
    }

    public bool CanSendAdvice(Guid runId, int seat, AdviceCategory category)
    {
        RequireRun(runId);
        ValidateCategory(category);
        SeatPermission permission = GetSeat(runId, seat);
        return !IsSilent && ExternalAdviceEnabled && permission.Send.Contains(category);
    }

    public bool CanReceiveAdvice(Guid runId, int seat, AdviceCategory category)
    {
        RequireRun(runId);
        ValidateCategory(category);
        return !IsSilent && GetSeat(runId, seat).Receive.Contains(category);
    }

    public bool TryQueueAdvice(Guid runId, int seat, AdviceCategory category)
    {
        RequireRun(runId);
        if (!CanSendAdvice(runId, seat, category))
            return false;
        return _pending.Add(new PendingAdvice(seat, category));
    }

    public void SetSilent(Guid runId, bool silent)
    {
        RequireRun(runId);
        if (silent && !IsSilent)
        {
            SessionReset?.Invoke();
            _pending.Clear();
            _localNativeDisplayConsent = false;
            ExternalAdviceEnabled = false;
            AutoDisplayEnabled = false;
            AutoDrawingEnabled = false;
            foreach (SeatPermission permission in _seats.Values)
            {
                permission.LocalHandConsent = false;
                permission.PeerHandConsent = false;
                permission.Send.Clear();
                permission.Receive.Clear();
            }
        }
        IsSilent = silent;
        if (silent) AdviceChanged?.Invoke();
    }

    private SeatPermission GetSeat(Guid runId, int seat)
    {
        RequireRun(runId);
        if (seat == _localSeat || !_seats.TryGetValue(seat, out SeatPermission? permission))
            throw new ArgumentOutOfRangeException(nameof(seat));
        return permission;
    }

    private void RequireRun(Guid runId)
    {
        if (runId == Guid.Empty || runId != _runId)
            throw new InvalidOperationException("设置调用不属于当前对局");
    }

    private static void ValidateCategory(AdviceCategory category)
    {
        if (!Enum.IsDefined(category))
            throw new ArgumentOutOfRangeException(nameof(category));
    }
}
