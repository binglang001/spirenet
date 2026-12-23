using System;
using System.Collections.Generic;

namespace SpireMultiplayerNet.Coop;

public enum LinkMessageKind
{
    Ping = 0,
    AdviceRequest = 1,
    AdviceResponse = 2,
    DisplayRequest = 3,
    DisplayResponse = 4,
    Reject = 5,
    HandsSnapshot = 6
}

public enum LinkRejectReason
{
    None,
    Unauthorized,
    WrongRun,
    WrongTarget,
    WrongVersion,
    OutOfOrder,
    Duplicate,
    Expired,
    Silent,
    Unsupported
}

public readonly record struct LinkEnvelope(
    int ProtocolVersion,
    Guid RunId,
    int SenderSeat,
    int TargetSeat,
    long Sequence,
    Guid MessageId,
    LinkMessageKind Kind,
    long ExpiresAtMilliseconds,
    int Capabilities,
    int PayloadCode,
    LinkRejectReason RejectReason,
    Guid SenderNonce,
    Guid TargetNonce);

public readonly record struct LinkHandshake(
    int ProtocolVersion, Guid RunId, int SenderSeat, int TargetSeat,
    Guid Nonce, Guid Echo, int Capabilities);

/// <summary>传输限定在受控的本机双端测试；握手只确认本局逐席许可和代次。</summary>
public sealed class LinkSession
{
    public const int CurrentProtocolVersion = 2;
    public const int HandCapability = 1;
    public const int PingCapability = 2;
    /// <summary>只对已确认支持此扩展的受控对端声明，旧版 v2 会拒绝未知位。</summary>
    public const int AdviceCapability = 4;
    private const int AdvicePayloadVersion = 1;
    private const int LegacyCapabilities = HandCapability | PingCapability;
    private const int KnownCapabilities = LegacyCapabilities | AdviceCapability;

    private sealed class Peer
    {
        public Guid LocalNonce;
        public Guid RemoteNonce;
        public int Capabilities;
        public bool Ready;
        public long NextSequence;
        public long LastReceived;
        public readonly HashSet<Guid> Seen = new();
    }

    private readonly HashSet<int> _peers = new();
    private readonly Dictionary<int, Peer> _authorized = new();
    private Guid _runId;
    private int _localSeat = -1;
    private bool _silent;
    private bool _open;

    public event Action<int>? PeerInvalidated;
    public bool IsOpen => _open && !_silent;
    public bool IsPeerAuthorized(int peerSeat) => _authorized.ContainsKey(peerSeat);
    public bool CanSendTo(int peerSeat) =>
        IsOpen && _authorized.TryGetValue(peerSeat, out Peer? peer) && peer.Ready;
    public bool SupportsHand(int peerSeat) =>
        CanSendTo(peerSeat) && (_authorized[peerSeat].Capabilities & HandCapability) != 0;
    /// <summary>仅表示当前代双方支持建议，不代表已获具体类别的收发许可。</summary>
    public bool SupportsAdvice(int peerSeat) =>
        CanSendTo(peerSeat) && (_authorized[peerSeat].Capabilities & AdviceCapability) != 0;
    internal bool Matches(Guid runId, int localSeat) => _runId == runId && _localSeat == localSeat;
    internal Guid HandGeneration(int peerSeat) =>
        SupportsHand(peerSeat) ? _authorized[peerSeat].LocalNonce : Guid.Empty;

    public void BeginRun(Guid runId, int localSeat, IEnumerable<int> peers)
    {
        if (runId == Guid.Empty || localSeat < 0) throw new ArgumentOutOfRangeException(nameof(localSeat));
        ArgumentNullException.ThrowIfNull(peers);
        HashSet<int> seats = new();
        foreach (int peer in peers)
            if (peer < 0 || peer == localSeat || !seats.Add(peer)) throw new ArgumentOutOfRangeException(nameof(peers));
        Close();
        _peers.Clear();
        _peers.UnionWith(seats);
        _runId = runId;
        _localSeat = localSeat;
        _silent = false;
    }

    public void SetSilent(bool silent)
    {
        _silent = silent;
        if (silent) Close();
    }

    public void SetPeerAuthorized(int peer, bool allowed)
    {
        if (!_peers.Contains(peer)) throw new ArgumentOutOfRangeException(nameof(peer));
        if (allowed)
        {
            if (_silent) throw new InvalidOperationException("静默期间不能授权");
            _authorized.TryAdd(peer, new Peer());
        }
        else if (_authorized.Remove(peer))
        {
            if (_authorized.Count == 0) _open = false;
            PeerInvalidated?.Invoke(peer);
        }
    }

    public void Open()
    {
        if (_runId == Guid.Empty) throw new InvalidOperationException("会话尚未开始");
        if (_silent || _authorized.Count == 0) throw new InvalidOperationException("会话未获许可");
        _open = true;
    }

    public void Close()
    {
        _open = false;
        foreach (int peer in new List<int>(_authorized.Keys)) SetPeerAuthorized(peer, false);
    }

    public LinkHandshake BeginHandshake(int peer, int capabilities)
    {
        if (!IsOpen || !_authorized.TryGetValue(peer, out Peer? prior))
            throw new InvalidOperationException("目标席未授权或会话未开启");
        if ((capabilities & ~KnownCapabilities) != 0) throw new ArgumentOutOfRangeException(nameof(capabilities));
        Peer state = new() { LocalNonce = Guid.NewGuid(), Capabilities = capabilities };
        _authorized[peer] = state;
        if (prior.LocalNonce != Guid.Empty) PeerInvalidated?.Invoke(peer);
        return Handshake(peer, state);
    }

    public bool TryConfirm(LinkHandshake hello, out LinkHandshake confirm)
    {
        confirm = default;
        if (!ValidHandshake(hello) || hello.Echo != Guid.Empty) return false;
        Peer peer = _authorized[hello.SenderSeat];
        if (peer.RemoteNonce != Guid.Empty) return false;
        peer.RemoteNonce = hello.Nonce;
        peer.Capabilities &= hello.Capabilities;
        confirm = Handshake(hello.SenderSeat, peer);
        return true;
    }

    public bool TryComplete(LinkHandshake confirm)
    {
        if (!ValidHandshake(confirm)) return false;
        Peer peer = _authorized[confirm.SenderSeat];
        if (confirm.Nonce != peer.RemoteNonce || confirm.Echo != peer.LocalNonce ||
            confirm.Capabilities != peer.Capabilities) return false;
        peer.Ready = true;
        return true;
    }

    private LinkHandshake Handshake(int seat, Peer peer) =>
        new(CurrentProtocolVersion, _runId, _localSeat, seat, peer.LocalNonce, peer.RemoteNonce, peer.Capabilities);

    private bool ValidHandshake(LinkHandshake message) =>
        IsOpen && message.ProtocolVersion == CurrentProtocolVersion && message.RunId == _runId &&
        message.TargetSeat == _localSeat && message.Nonce != Guid.Empty &&
        _authorized.TryGetValue(message.SenderSeat, out Peer? peer) && !peer.Ready &&
        peer.LocalNonce != Guid.Empty && message.Nonce != peer.LocalNonce &&
        (message.Capabilities & ~KnownCapabilities) == 0;

    public LinkEnvelope Create(int targetSeat, LinkMessageKind kind, int payloadCode, int capabilities, long now, long ttl)
    {
        if (!CanSendTo(targetSeat)) throw new InvalidOperationException("目标席未完成握手");
        Peer peer = _authorized[targetSeat];
        if (!CanCarry(peer, kind, capabilities, payloadCode, LinkRejectReason.None))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (ttl <= 0) throw new ArgumentOutOfRangeException(nameof(ttl));
        long expires = checked(now + ttl);
        return new(CurrentProtocolVersion, _runId, _localSeat, targetSeat, checked(++peer.NextSequence),
            Guid.NewGuid(), kind, expires, capabilities, payloadCode, LinkRejectReason.None,
            peer.LocalNonce, peer.RemoteNonce);
    }

    public bool TryAccept(LinkEnvelope message, long now, out LinkRejectReason reason)
    {
        reason = Validate(message, now);
        if (reason != LinkRejectReason.None) return false;
        Peer peer = _authorized[message.SenderSeat];
        peer.Seen.Add(message.MessageId);
        peer.LastReceived = message.Sequence;
        return true;
    }

    // 上层完成负载校验后才提交接收序号，避免错误负载堵塞后续有效消息。
    internal LinkRejectReason Validate(LinkEnvelope message, long now)
    {
        if (!IsOpen) return LinkRejectReason.Silent;
        if (message.ProtocolVersion != CurrentProtocolVersion) return LinkRejectReason.WrongVersion;
        if (message.RunId != _runId) return LinkRejectReason.WrongRun;
        if (message.TargetSeat != _localSeat || !_authorized.TryGetValue(message.SenderSeat, out Peer? peer))
            return LinkRejectReason.WrongTarget;
        if (!peer.Ready || message.SenderNonce != peer.RemoteNonce || message.TargetNonce != peer.LocalNonce)
            return LinkRejectReason.Unauthorized;
        if (message.MessageId == Guid.Empty ||
            !CanCarry(peer, message.Kind, message.Capabilities, message.PayloadCode, message.RejectReason))
            return LinkRejectReason.Unsupported;
        if (message.ExpiresAtMilliseconds <= now) return LinkRejectReason.Expired;
        if (peer.Seen.Contains(message.MessageId)) return LinkRejectReason.Duplicate;
        if (message.Sequence <= peer.LastReceived) return LinkRejectReason.OutOfOrder;
        return LinkRejectReason.None;
    }

    private static bool CanCarry(Peer peer, LinkMessageKind kind, int capabilities,
        int payloadCode, LinkRejectReason rejection)
    {
        if (kind == LinkMessageKind.Reject)
            return capabilities == 0 && rejection != LinkRejectReason.None && Enum.IsDefined(rejection);
        if (rejection != LinkRejectReason.None) return false;
        return kind switch
        {
            // 旧探测消息仅能携带原协议中的已协商能力位。
            LinkMessageKind.Ping => (capabilities & ~LegacyCapabilities) == 0 &&
                (capabilities & ~peer.Capabilities) == 0,
            LinkMessageKind.AdviceRequest or LinkMessageKind.AdviceResponse =>
                payloadCode == AdvicePayloadVersion && capabilities == AdviceCapability &&
                (peer.Capabilities & AdviceCapability) != 0,
            LinkMessageKind.HandsSnapshot => capabilities == HandCapability && (peer.Capabilities & HandCapability) != 0,
            _ => false
        };
    }

    public LinkEnvelope Rejection(LinkEnvelope message, LinkRejectReason reason, long now)
    {
        if (message.Kind == LinkMessageKind.Reject || !Enum.IsDefined(reason) ||
            reason == LinkRejectReason.None || !TryAccept(message, now, out _))
            throw new InvalidOperationException("无效或未授权的拒绝回执");
        return Create(message.SenderSeat, LinkMessageKind.Ping, 0, 0, now, checked(message.ExpiresAtMilliseconds - now))
            with { Kind = LinkMessageKind.Reject, RejectReason = reason };
    }
}
