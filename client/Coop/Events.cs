using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

public enum EventKind { Personal, Vote, CrossSeat, Shared }

// LocalId 仅用于本席当前菜单。PublicId 只取本事件本页双方能独立核验的公开序号。
public readonly record struct EventOption(int LocalId, int Benefit, int Cost = 0, bool Enabled = true,
    EventKind Kind = EventKind.Personal, int? PublicId = null, int? Requester = null, int? Responder = null,
    int? Beneficiary = null, int? Resource = null);
public readonly record struct EventChoice(EventOption Option, bool ExplainDisagreement);

public sealed record EventPage(Guid RunId, int Seat, AdviceScene Scene, IReadOnlyList<EventOption> Options)
{
    // 公开投票按席记录。已恢复按受益席、已占用按资源号、已结算按本页公开号记录。
    public IReadOnlyDictionary<int, int>? Votes { get; init; }
    public IReadOnlySet<int>? Recovered { get; init; }
    public IReadOnlySet<int>? Taken { get; init; }
    public IReadOnlySet<int>? Resolved { get; init; }

    internal bool Valid(AdviceView view, Func<int, bool> hasPeer)
    {
        bool Known(int seat) => seat == Seat || hasPeer(seat);
        if (RunId != view.RunId || Seat != view.Seat || Scene != view.Scene || Options == null ||
            Votes?.Any(v => !Known(v.Key) || v.Value < 0) == true) return false;
        HashSet<int> local = new(), targets = new();
        foreach (var option in Options)
        {
            if (option.LocalId < 0 || !local.Add(option.LocalId) || option.Cost < 0 ||
                !Enum.IsDefined(option.Kind) || option.Beneficiary is int who && !Known(who)) return false;
            if (option.Kind == EventKind.Personal)
            {
                if (option.PublicId != null) return false;
            }
            else if (option.PublicId is not int id || id < 0 || !targets.Add(id)) return false;
            if (option.Kind == EventKind.CrossSeat)
            {
                if (option.Requester is not int from || option.Responder is not int to || from == to ||
                    !Known(from) || !Known(to) || from != Seat && to != Seat || option.Beneficiary == null) return false;
            }
            else if (option.Requester != null || option.Responder != null) return false;
            if (option.Kind == EventKind.Shared ? option.Resource is not >= 0 : option.Resource != null) return false;
        }
        return true;
    }
}

// 每次从本席快照重算，不保存菜单。翻页即清空拒绝和分歧记录。
internal sealed class EventDecision
{
    private readonly HashSet<(int Target, int Requester, int Responder)> _declined = new();
    private bool _explained;

    public void Reset()
    {
        _declined.Clear();
        _explained = false;
    }

    // 一般建议由会话逐席、逐向去重。只有跨席选项依赖指定双方的配合。
    public void Decline(EventPage page, int target)
    {
        foreach (var option in page.Options)
            if (option.PublicId == target && option is
                { Kind: EventKind.CrossSeat, Requester: int from, Responder: int to })
                _declined.Add((target, from, to));
    }

    private bool Available(EventPage page, EventOption option) =>
        option.Enabled &&
        !(option.PublicId is int id && page.Resolved?.Contains(id) == true) &&
        !(option is { PublicId: int target, Requester: int from, Responder: int to } &&
            _declined.Contains((target, from, to))) &&
        !(option.Beneficiary is int who && page.Recovered?.Contains(who) == true) &&
        !(option.Resource is int resource && page.Taken?.Contains(resource) == true);

    public ResourceStamp? Visible(EventPage page, AdviceIntent intent, int peer, bool incoming)
    {
        if (intent is not (AdviceCategory.Suggestion, AdviceTarget.EventOption, int target)) return null;
        foreach (var option in page.Options)
        {
            if (option.PublicId != target || !Available(page, option)) continue;
            if (option.Kind == EventKind.CrossSeat && (option.Requester != (incoming ? peer : page.Seat) ||
                option.Responder != (incoming ? page.Seat : peer))) return null;
            // 本席核对期间绑定公开对象，不把本地观察修订当成跨端标识。
            return new ResourceStamp(((long)option.Kind << 32) | (uint)(option.Resource ?? -1),
                option.Beneficiary ?? -1);
        }
        return null;
    }

    public EventChoice? Choose(EventPage page)
    {
        int Support(EventOption option) => option.Kind == EventKind.Vote
            ? page.Votes?.Values.Count(id => id == option.PublicId) ?? 0 : 0;
        var choices = page.Options.Where(option => Available(page, option))
            .OrderByDescending(Support)
            .ThenByDescending(option => (long)option.Benefit - option.Cost)
            .ThenBy(option => option.PublicId ?? long.MaxValue)
            .ThenBy(option => option.LocalId);
        if (choices.FirstOrDefault() is not { Enabled: true } choice) return null;
        bool explain = !_explained && choice.Kind == EventKind.Vote &&
            page.Votes?.Values.Any(id => id != choice.PublicId) == true;
        if (explain) _explained = true;
        return new(choice, explain);
    }
}
