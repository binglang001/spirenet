using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

public enum AdviceSceneKind { Combat = 1, Map, Event }
public enum AdviceTarget { None, Enemy, StrengthOnSeat, RemainingOrderUnknown, MapNode, EventOption }
public enum AdviceAnswer { None, Accept, Decline, Alternative }
public enum AdviceStage { Queued, Unconfirmed, Delivered, Answered, Fulfilled }
public readonly record struct AdviceScene(AdviceSceneKind Kind, int Number, int Turn);
public readonly record struct AdviceIntent(AdviceCategory Category, AdviceTarget Target = AdviceTarget.None, int? Index = null)
{
    // 地图场景保留独立场景号，Turn 为幕，非负 Index 的高 15 位为行、低 16 位为列。
    public static AdviceIntent? Route(AdviceScene scene, MapKey key) =>
        scene is (AdviceSceneKind.Map, >= 0, >= 0) && scene.Turn == key.Act &&
        key.Row is >= 0 and <= short.MaxValue && key.Column is >= 0 and <= ushort.MaxValue
            ? new(AdviceCategory.RouteProposal, AdviceTarget.MapNode, key.Row << 16 | key.Column) : null;
}
public readonly record struct AdviceView(Guid RunId, int Seat, AdviceScene Scene, long Revision, IReadOnlySet<int> VisibleEnemies)
{
    public ResourceView? Resources { get; init; }
    public RouteMap? Map { get; init; }
    public EventPage? Event { get; init; }
}
public readonly record struct AdvicePayload(Guid RequestId, AdviceScene Scene, long Revision, AdviceIntent Intent, AdviceAnswer Answer);
public readonly record struct AdvicePacket(LinkEnvelope Envelope, AdvicePayload Payload);
public sealed record AdviceItem(AdvicePayload Request, bool Incoming, long Deadline, AdviceStage Stage,
    long LocalRevision, AdviceAnswer Answer = AdviceAnswer.None)
{
    internal Guid RequestMessageId { get; init; }
    internal ResourceStamp Stamp { get; init; }
    public bool DuplicateUseRisk => Request.Intent.Category == AdviceCategory.PotionRequest && !Stamp.Confirmed;
    public bool SelfReported => Incoming && Request.Intent.Category == AdviceCategory.DrawPileNotice;
}

/// <summary>一个本席会话管理本局建议。仅返回结构化记录，链路握手不授予任何业务许可。</summary>
public sealed class AdviceSession
{
    private readonly CoopSettings _settings;
    private readonly LinkSession _link;
    private readonly Guid _run;
    private readonly int _local;
    private readonly Dictionary<PendingAdvice, (bool Send, bool Receive)> _peer = new();
    private readonly Dictionary<PendingAdvice, AdviceItem> _active = new();
    // 每份观察只有一次独立结算，同一需求最多一个承诺。撤单后仅供本次动作核对。
    private (PendingAdvice Key, AdviceItem Item, StrengthSettlement Settlement)? _settled;
    private readonly HashSet<(int Seat, Guid Id)> _ids = new();
    private readonly HashSet<(int Seat, bool Incoming, AdviceIntent Intent)> _asked = new();
    private readonly Dictionary<int, long> _revision = new();
    private readonly EventDecision _events = new();
    private AdviceScene _scene;
    private long _now = -1, _observed = -1;
    private bool _ended;

    public AdviceSession(CoopSettings settings, LinkSession link, Guid run, int local)
    {
        if (run == Guid.Empty || !settings.Matches(run, local) || !link.Matches(run, local))
            throw new ArgumentException("建议会话身份不一致");
        _settings = settings; _link = link; _run = run; _local = local;
        settings.AdviceChanged += Recheck;
        settings.AdviceRunEnded += End;
        link.PeerInvalidated += Disconnect;
    }

    private void End()
    {
        _ended = true; Recheck(); _ids.Clear(); _asked.Clear(); _revision.Clear(); _events.Reset();
        _settings.AdviceChanged -= Recheck;
        _settings.AdviceRunEnded -= End;
        _link.PeerInvalidated -= Disconnect;
    }
    private void Disconnect(int seat)
    {
        foreach (var key in _peer.Keys.Where(k => k.Seat == seat).ToArray()) _peer.Remove(key);
        _ids.RemoveWhere(x => x.Seat == seat); _revision.Remove(seat); Recheck();
    }
    private void Release(PendingAdvice key)
    {
        if (_active.Remove(key, out var item) && !item.Incoming) _settings.ReleaseAdvice(key);
    }
    private void Recheck()
    {
        if (_ended || _settings.IsSilent) _peer.Clear();
        if (_settled is { } pending && !Allowed(pending.Key, pending.Item.Incoming)) _settled = null;
        foreach (var (key, item) in _active)
            if (!Allowed(key, item.Incoming)) Release(key);
    }
    private bool Allowed(PendingAdvice key, bool incoming) =>
        _peer.TryGetValue(key, out var p) && _link.SupportsAdvice(key.Seat) && _link.Matches(_run, _local) &&
        (incoming ? p.Send && _settings.CanReceiveAdvice(_run, key.Seat, key.Category)
                  : p.Receive && _settings.CanSendAdvice(_run, key.Seat, key.Category));

    // 只接收可信初始化方确认的当代逐向许可，断线后必须重新确认。
    public bool SetPeerPermission(PendingAdvice key, bool send, bool receive)
    {
        if (_ended || _settings.IsSilent || !_settings.HasPeer(key.Seat) || !_link.Matches(_run, _local) ||
            !_link.SupportsAdvice(key.Seat) || !Enum.IsDefined(key.Category)) return false;
        _peer[key] = (send, receive); Recheck(); return true;
    }

    private ResourceStamp? Visible(AdviceIntent intent, AdviceView view, int peer, bool incoming, Guid id) =>
        view.Scene.Kind == AdviceSceneKind.Event ? _events.Visible(view.Event!, intent, peer, incoming) :
        view.Scene.Kind == AdviceSceneKind.Map
            ? intent is (AdviceCategory.RouteProposal, AdviceTarget.MapNode, int index) && index >= 0 &&
                view.Map is { } map && map.CanStep(map.Current, new(view.Scene.Turn, index >> 16, index & ushort.MaxValue))
                ? new ResourceStamp(view.Revision) : null
            : intent switch
    {
        (AdviceCategory.DisplayRequest, AdviceTarget.None, null) => new ResourceStamp(),
        (AdviceCategory.Suggestion, AdviceTarget.Enemy, int i) when i >= 0 && view.VisibleEnemies.Contains(i) => new ResourceStamp(),
        (AdviceCategory.PotionRequest, AdviceTarget.StrengthOnSeat, int seat) when seat == _local || _settings.HasPeer(seat)
            => view.Resources?.Strength(incoming ? _local : peer, seat, incoming, id, incoming ? peer : _local),
        (AdviceCategory.DrawPileNotice, AdviceTarget.RemainingOrderUnknown, >= 0)
            when incoming || view.Resources?.LocalPile is { Verified: true } pile &&
                pile.Owner == _local && pile.Remaining == intent.Index => new ResourceStamp(view.Revision),
        _ => null
    };
    // 许可撤销后只保留本回合已告知标志，不能从去重键恢复张数。
    private static AdviceIntent LimitKey(AdviceIntent intent) =>
        intent.Category == AdviceCategory.DrawPileNotice ? new(intent.Category) : intent;
    private bool Committed(AdviceIntent intent) => intent.Category == AdviceCategory.PotionRequest &&
        _active.Values.Any(item => item.Request.Intent == intent && item.Answer == AdviceAnswer.Accept);
    public bool Update(AdviceView view, long now)
    {
        var s = view.Scene;
        if (_ended || view.RunId != _run || view.Seat != _local || now < 0 || now < _now) return false;
        _now = now;
        bool valid = s.Number >= 0 && s.Turn >= 0 &&
            (s.Kind == AdviceSceneKind.Combat && view.VisibleEnemies != null ||
             s.Kind == AdviceSceneKind.Map && view.Map?.Current.Act == s.Turn ||
             s.Kind == AdviceSceneKind.Event && view.Event?.Valid(view, _settings.HasPeer) == true) &&
            (s.Number > _scene.Number || s.Number == _scene.Number && (_observed < 0 || s == _scene ||
                s.Kind is AdviceSceneKind.Combat or AdviceSceneKind.Event && _scene.Kind == s.Kind && s.Turn > _scene.Turn)) &&
            view.Revision >= 0 && (s != _scene || view.Revision >= _observed);
        var settlement = view.Resources?.Settled;
        if (_settled is { } pending && (!valid || s != _scene || now >= pending.Item.Deadline ||
            view.Revision != pending.Settlement.Revision || settlement != pending.Settlement)) _settled = null;
        foreach (var (key, item) in _active)
            if (!valid || s != _scene || now >= item.Deadline) Release(key);
            else if (key.Category == AdviceCategory.PotionRequest && item.Answer == AdviceAnswer.Accept &&
                view.Revision > item.LocalRevision && settlement is { } used &&
                used == new StrengthSettlement(item.Incoming ? _local : key.Seat, item.Request.Intent.Index!.Value,
                    item.Stamp.Inventory, item.Stamp.Need, view.Revision))
            {
                _settled = (key, item, used);
                Release(key);
            }
            else if (Visible(item.Request.Intent, view, key.Seat, item.Incoming, item.Request.RequestId) is not { } stamp ||
                !item.Stamp.StillValid(stamp)) Release(key);
            else if (stamp != item.Stamp) _active[key] = item with { Stamp = stamp };
        if (!valid) return false;
        if (s != _scene) { _asked.Clear(); _revision.Clear(); _events.Reset(); }
        else if (s.Kind == AdviceSceneKind.Map && view.Revision > _observed) _asked.Clear();
        _scene = s; _observed = view.Revision; return true;
    }
    public EventChoice? ChooseEvent(AdviceView view, long now) =>
        Update(view, now) && view.Scene.Kind == AdviceSceneKind.Event ? _events.Choose(view.Event!) : null;
    public AdviceItem? Current(PendingAdvice key, AdviceView view, long now) =>
        Update(view, now) ? _active.GetValueOrDefault(key) : null;

    public AdviceItem? Queue(int seat, AdviceIntent intent, AdviceView view, long now, long deadline)
    {
        PendingAdvice key = new(seat, intent.Category);
        if (!Update(view, now) || !Allowed(key, false) || deadline <= now ||
            Visible(intent, view, seat, false, Guid.Empty) is not { } stamp || Committed(intent) ||
            _active.ContainsKey(key) || _asked.Contains((seat, false, LimitKey(intent))) ||
            !_settings.TryQueueAdvice(_run, seat, key.Category)) return null;
        AdvicePayload body = new(Guid.NewGuid(), _scene, _observed, intent, AdviceAnswer.None);
        _ids.Add((seat, body.RequestId)); _asked.Add((seat, false, LimitKey(intent)));
        return _active[key] = new(body, false, deadline, AdviceStage.Queued, _observed) { Stamp = stamp };
    }
    public AdvicePacket? Send(PendingAdvice key, Guid id, AdviceView view, long now)
    {
        if (Current(key, view, now) is not { Stage: AdviceStage.Queued } item || item.Request.RequestId != id) return null;
        var packet = Create(key, item, AdviceAnswer.None);
        _active[key] = item with { Stage = AdviceStage.Unconfirmed, RequestMessageId = packet.Envelope.MessageId };
        return packet;
    }
    // 仅在传输层明确确认原请求到达时调用。
    public bool ConfirmDelivery(PendingAdvice key, Guid id, AdviceView view, long now)
    {
        if (Current(key, view, now) is not { Stage: AdviceStage.Unconfirmed } item || item.Request.RequestId != id) return false;
        _active[key] = item with { Stage = AdviceStage.Delivered };
        return true;
    }
    private AdvicePacket Create(PendingAdvice key, AdviceItem item, AdviceAnswer answer) =>
        new(_link.Create(key.Seat, item.Incoming ? LinkMessageKind.AdviceResponse : LinkMessageKind.AdviceRequest,
            1, LinkSession.AdviceCapability, _now, item.Deadline - _now),
            item.Request with { Revision = _observed, Answer = answer });

    public AdviceItem? Receive(AdvicePacket packet, AdviceView view, long now)
    {
        var (e, body) = packet;
        var (id, scene, revision, intent, answer) = body;
        PendingAdvice key = new(e.SenderSeat, intent.Category);
        bool request = e.Kind == LinkMessageKind.AdviceRequest;
        if (_link.Validate(e, now) != LinkRejectReason.None || !Update(view, now) || !Allowed(key, true) ||
            Visible(intent, view, key.Seat, request, id) is not { } stamp || scene != _scene ||
            scene.Kind == AdviceSceneKind.Map && revision != _observed ||
            Committed(intent) || !request && key.Category == AdviceCategory.DrawPileNotice ||
            id == Guid.Empty || id == e.MessageId ||
            revision < _revision.GetValueOrDefault(key.Seat) || !Enum.IsDefined(answer)) return null;
        var prior = _active.GetValueOrDefault(key);
        if (request)
        {
            if (answer != AdviceAnswer.None || prior != null || _ids.Contains((key.Seat, id)) ||
                _asked.Contains((key.Seat, true, LimitKey(intent)))) return null;
        }
        else if (e.Kind != LinkMessageKind.AdviceResponse || answer == AdviceAnswer.None ||
            prior is not { Incoming: false, Stage: AdviceStage.Unconfirmed or AdviceStage.Delivered } ||
            prior.Request.RequestId != id || prior.RequestMessageId == e.MessageId ||
            prior.Request.Intent != intent || prior.Deadline != e.ExpiresAtMilliseconds)
            return null;
        if (!_link.TryAccept(e, now, out _)) return null;
        PendingAdvice notice = new(key.Seat, AdviceCategory.DrawPileNotice);
        if (_active.GetValueOrDefault(notice) is { SelfReported: true } report && revision > report.Request.Revision)
            Release(notice);
        _revision[key.Seat] = revision;
        if (!request) return Answered(key, prior!, answer, view.Event);
        _ids.Add((key.Seat, id)); _asked.Add((key.Seat, true, LimitKey(intent)));
        return _active[key] = new(body, true, e.ExpiresAtMilliseconds, AdviceStage.Delivered, _observed) { Stamp = stamp };
    }

    // 显式作答；无外发许可时仅改变本地状态。
    public AdviceItem? Reply(PendingAdvice key, Guid id, AdviceAnswer answer, AdviceView view, long now, out AdvicePacket? packet)
    {
        packet = null;
        if (Current(key, view, now) is not { Incoming: true, Stage: AdviceStage.Delivered, SelfReported: false } item ||
            item.Request.RequestId != id || !Enum.IsDefined(answer) || answer == AdviceAnswer.None) return null;
        if (Allowed(key, false)) packet = Create(key, item, answer);
        return Answered(key, item, answer, view.Event);
    }
    private AdviceItem Answered(PendingAdvice key, AdviceItem item, AdviceAnswer answer, EventPage? page)
    {
        var result = item with { Stage = AdviceStage.Answered, Answer = answer, LocalRevision = _observed };
        if (answer == AdviceAnswer.Accept)
        {
            _active[key] = result;
            if (key.Category == AdviceCategory.PotionRequest)
                foreach (var (other, competing) in _active)
                    if (other != key && competing.Request.Intent == item.Request.Intent) Release(other);
        }
        else
        {
            if (page != null && item.Request.Intent is (_, AdviceTarget.EventOption, int target))
                _events.Decline(page, target);
            Release(key);
        }
        return result;
    }

    // 仅由本机合法观察入口报告实际执行者和已发生的公开动作。
    public AdviceItem? ObserveAction(PendingAdvice key, Guid id, int actor, AdviceIntent action, AdviceView view, long now)
    {
        if (key.Category == AdviceCategory.PotionRequest)
        {
            if (!Update(view, now) || _settled is not { } pending || pending.Key != key ||
                pending.Item.Request.RequestId != id || actor != pending.Settlement.Holder ||
                action != pending.Item.Request.Intent) return null;
            _settled = null;
            return pending.Item with { Stage = AdviceStage.Fulfilled };
        }
        if (Current(key, view, now) is not { Answer: AdviceAnswer.Accept } item || item.Request.RequestId != id ||
            actor != (item.Incoming ? _local : key.Seat) || action != item.Request.Intent || _observed <= item.LocalRevision)
            return null;
        Release(key); return item with { Stage = AdviceStage.Fulfilled };
    }
}
