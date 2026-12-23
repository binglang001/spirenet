using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

public readonly record struct HandCardCount(int CardId, int Count);

/// <summary>仅承载发送席本人声明完整的当前手牌快照。</summary>
public sealed class HandSnapshot
{
    public Guid RunId { get; }
    public int OwnerSeat { get; }
    public int CombatId { get; }
    public int Turn { get; }
    public long Revision { get; }
    public bool IsComplete { get; }
    public IReadOnlyList<HandCardCount> Cards { get; }

    public HandSnapshot(Guid runId, int ownerSeat, int combatId, int turn, long revision, bool isComplete,
        IEnumerable<HandCardCount> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        RunId = runId; OwnerSeat = ownerSeat; CombatId = combatId; Turn = turn; Revision = revision; IsComplete = isComplete;
        Cards = new ReadOnlyCollection<HandCardCount>(cards.ToArray());
    }
}

public sealed record HandSnapshotTransfer(LinkEnvelope Envelope, HandSnapshot Snapshot);

public enum HandSnapshotFailure
{
    None, Unauthorized, WrongRun, WrongSource, WrongTarget, WrongContext,
    IncompleteSource, InvalidCards, OutOfOrder, LinkRejected
}

/// <summary>在已授权逐席会话上验证完整手牌快照。此类不提供网络传输。</summary>
public sealed class HandSnapshotChannel
{
    public const int SnapshotFormat = 1;
    private readonly CoopSettings _settings;
    private readonly LinkSession _link;
    private readonly HashSet<int> _peers = new();
    private readonly Dictionary<int, (HandSnapshot Snapshot, Guid Token)> _received = new();
    private readonly Dictionary<int, long> _lastRevision = new();
    private readonly Dictionary<int, long> _expires = new();
    private Guid _runId;
    private int _localSeat = -1;
    private int _combatId = -1;
    private int _turn = -1;
    private long _contextVersion;
    private long _nextRevision;

    public HandSnapshotChannel(CoopSettings settings, LinkSession link)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _link = link ?? throw new ArgumentNullException(nameof(link));
    }

    public void BeginRun(Guid runId, int localSeat, IEnumerable<int> peerSeats)
    {
        if (runId == Guid.Empty || localSeat < 0) throw new ArgumentOutOfRangeException(nameof(localSeat));
        ArgumentNullException.ThrowIfNull(peerSeats);
        HashSet<int> peers = new();
        foreach (int peer in peerSeats)
            if (peer < 0 || peer == localSeat || !peers.Add(peer)) throw new ArgumentOutOfRangeException(nameof(peerSeats));
        Close(); _runId = runId; _localSeat = localSeat; _peers.UnionWith(peers);
        _link.PeerInvalidated += ForgetPeer;
        _settings.HandRevoked += OnHandRevoked;
        _settings.SessionReset += ResetSession;
    }

    public void BeginTurn(Guid runId, int combatId, int turn)
    {
        RequireRun(runId);
        if (combatId < 0 || turn < 0) throw new ArgumentOutOfRangeException(nameof(combatId));
        if (_combatId != combatId || _turn != turn)
        {
            _contextVersion++;
            _received.Clear();
        }
        _combatId = combatId; _turn = turn;
    }

    public bool TryCreate(int targetSeat, int sourceSeat, bool sourceComplete,
        IEnumerable<HandCardCount> cards, long now, long ttl,
        out HandSnapshotTransfer? transfer, out HandSnapshotFailure failure)
    {
        transfer = null; failure = HandSnapshotFailure.None;
        if (!CanShare(targetSeat, now)) return Fail(HandSnapshotFailure.Unauthorized, out failure);
        if (sourceSeat != _localSeat) return Fail(HandSnapshotFailure.WrongSource, out failure);
        if (_combatId < 0 || _turn < 0) return Fail(HandSnapshotFailure.WrongContext, out failure);
        if (!sourceComplete) return Fail(HandSnapshotFailure.IncompleteSource, out failure);
        long context = _contextVersion;
        Guid generation = _link.HandGeneration(targetSeat);
        if (!TryNormalize(cards, out HandCardCount[] normalized)) return Fail(HandSnapshotFailure.InvalidCards, out failure);

        // 枚举牌面期间可能切换回合或重新握手，不得把旧输入标成新状态。
        if (context != _contextVersion) return Fail(HandSnapshotFailure.WrongContext, out failure);
        if (!CanShare(targetSeat, now) || generation != _link.HandGeneration(targetSeat))
            return Fail(HandSnapshotFailure.Unauthorized, out failure);
        long revision = checked(++_nextRevision);
        HandSnapshot snapshot = new(_runId, _localSeat, _combatId, _turn, revision, isComplete: true, cards: normalized);
        LinkEnvelope envelope = _link.Create(targetSeat, LinkMessageKind.HandsSnapshot,
            payloadCode: SnapshotFormat, capabilities: LinkSession.HandCapability, now, ttl);
        if (envelope.RunId != _runId || envelope.SenderSeat != _localSeat ||
            envelope.TargetSeat != targetSeat || envelope.Kind != LinkMessageKind.HandsSnapshot)
            return Fail(HandSnapshotFailure.WrongRun, out failure);
        transfer = new HandSnapshotTransfer(envelope, snapshot);
        // 单向发送不能延长等待对端的期限，只有有效回包可以续期。
        _expires.TryAdd(targetSeat, envelope.ExpiresAtMilliseconds);
        return true;
    }

    public bool TryReceive(HandSnapshotTransfer transfer, long now, out HandSnapshotFailure failure)
    {
        failure = HandSnapshotFailure.None;
        if (transfer?.Snapshot is null) return Fail(HandSnapshotFailure.InvalidCards, out failure);
        LinkEnvelope envelope = transfer.Envelope;
        HandSnapshot snapshot = transfer.Snapshot;
        if (!_peers.Contains(envelope.SenderSeat) || envelope.TargetSeat != _localSeat)
            return Fail(HandSnapshotFailure.WrongTarget, out failure);
        if (!CanShare(envelope.SenderSeat, now)) return Fail(HandSnapshotFailure.Unauthorized, out failure);
        if (envelope.Kind != LinkMessageKind.HandsSnapshot || envelope.PayloadCode != SnapshotFormat ||
            envelope.RunId != _runId || snapshot.RunId != _runId)
            return Fail(HandSnapshotFailure.WrongRun, out failure);
        if (snapshot.OwnerSeat != envelope.SenderSeat)
            return Fail(HandSnapshotFailure.WrongSource, out failure);
        if (snapshot.CombatId != _combatId || snapshot.Turn != _turn || _combatId < 0)
            return Fail(HandSnapshotFailure.WrongContext, out failure);
        if (_link.Validate(envelope, now) != LinkRejectReason.None)
            return Fail(HandSnapshotFailure.LinkRejected, out failure);
        if (snapshot.Revision <= _lastRevision.GetValueOrDefault(envelope.SenderSeat))
            return Fail(HandSnapshotFailure.OutOfOrder, out failure);
        if (!snapshot.IsComplete || !IsCanonical(snapshot.Cards))
        {
            // 仅当前授权代次的新修订能够推翻已确认的快照，旧包不可触发清理。
            if (_received.ContainsKey(envelope.SenderSeat)) ClearPeer(envelope.SenderSeat);
            return Fail(snapshot.IsComplete ? HandSnapshotFailure.InvalidCards : HandSnapshotFailure.IncompleteSource,
                out failure);
        }
        if (!_link.TryAccept(envelope, now, out _)) return Fail(HandSnapshotFailure.LinkRejected, out failure);

        _received[envelope.SenderSeat] = (snapshot, Guid.NewGuid());
        _expires[envelope.SenderSeat] = envelope.ExpiresAtMilliseconds;
        _lastRevision[envelope.SenderSeat] = snapshot.Revision;
        return true;
    }

    public IReadOnlyList<HandCardCount> Current(int peerSeat, long now) =>
        CanShare(peerSeat, now) && _received.TryGetValue(peerSeat, out var entry)
            ? entry.Snapshot.Cards : Array.Empty<HandCardCount>();

    public SharingMode EffectiveMode(int peerSeat, long now) =>
        CanShare(peerSeat, now) && _received.ContainsKey(peerSeat) ? SharingMode.Efficient : SharingMode.Persona;

    /// <summary>派生结果提交前必须再次核对令牌。令牌不包含牌面。</summary>
    public Guid CaptureResultToken(int peerSeat, long now) =>
        CanShare(peerSeat, now) && _received.TryGetValue(peerSeat, out var entry) ? entry.Token : Guid.Empty;

    public bool IsResultCurrent(int peerSeat, Guid token, long now) =>
        token != Guid.Empty && CaptureResultToken(peerSeat, now) == token;

    public void Expire(long now)
    {
        foreach (int peerSeat in _peers) ExpirePeer(peerSeat, now);
    }

    private void ExpirePeer(int peerSeat, long now)
    {
        if (_expires.TryGetValue(peerSeat, out long deadline) && now >= deadline)
            ClearPeer(peerSeat);
    }

    private void OnHandRevoked(int peerSeat)
    {
        // 未完成的握手也要废弃；已协商为不传手牌的通道可继续使用。
        if (!_link.CanSendTo(peerSeat) || _link.SupportsHand(peerSeat)) ClearPeer(peerSeat);
    }

    /// <summary>公开出牌与快照无法对齐时中止该席，禁止迟到的旧包恢复牌面。</summary>
    public void ClearPeer(int peerSeat)
    {
        if (_peers.Contains(peerSeat) && _link.Matches(_runId, _localSeat) && _link.IsPeerAuthorized(peerSeat))
            _link.SetPeerAuthorized(peerSeat, false);
        else
            ForgetPeer(peerSeat);
    }

    private void ForgetPeer(int peerSeat)
    {
        _received.Remove(peerSeat);
        _lastRevision.Remove(peerSeat);
        _expires.Remove(peerSeat);
        _settings.ForgetPeerConsent(_runId, _localSeat, peerSeat);
    }

    private void ResetSession()
    {
        if (_runId != Guid.Empty && _link.Matches(_runId, _localSeat)) _link.Close();
    }

    public void Close()
    {
        ResetSession();
        Clear();
    }

    private bool CanShare(int peerSeat, long now)
    {
        ExpirePeer(peerSeat, now);
        if (_runId == Guid.Empty || !_peers.Contains(peerSeat) || !_settings.Matches(_runId, _localSeat)
            || !_link.Matches(_runId, _localSeat)
            || !_link.SupportsHand(peerSeat)) return false;
        try { return _settings.ActualMode(_runId, peerSeat) == SharingMode.Efficient; }
        catch (ArgumentOutOfRangeException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private bool TryNormalize(IEnumerable<HandCardCount> cards, out HandCardCount[] normalized)
    {
        normalized = Array.Empty<HandCardCount>();
        if (cards is null) return false;
        try
        {
            Dictionary<int, int> counts = new();
            foreach (HandCardCount card in cards)
            {
                if (card.CardId < 2 || card.Count <= 0) return false;
                counts[card.CardId] = checked(counts.GetValueOrDefault(card.CardId) + card.Count);
            }
            normalized = counts.OrderBy(pair => pair.Key)
                .Select(pair => new HandCardCount(pair.Key, pair.Value)).ToArray();
            return true;
        }
        catch (OverflowException) { return false; }
    }

    private static bool IsCanonical(IReadOnlyList<HandCardCount> cards)
    {
        int prior = 1;
        foreach (HandCardCount card in cards)
        {
            if (card.CardId <= prior || card.Count <= 0) return false;
            prior = card.CardId;
        }
        return true;
    }

    private static bool Fail(HandSnapshotFailure value, out HandSnapshotFailure failure)
    {
        failure = value; return false;
    }

    private void RequireRun(Guid runId)
    {
        if (runId == Guid.Empty || runId != _runId) throw new InvalidOperationException("快照不属于当前对局");
    }

    private void Clear()
    {
        _link.PeerInvalidated -= ForgetPeer;
        _settings.HandRevoked -= OnHandRevoked;
        _settings.SessionReset -= ResetSession;
        _peers.Clear(); _received.Clear(); _lastRevision.Clear(); _expires.Clear();
        _runId = Guid.Empty; _localSeat = _combatId = _turn = -1; _nextRevision = 0;
    }
}
