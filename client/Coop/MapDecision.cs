using System.Collections.Generic;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

public readonly record struct MapObservation(long Revision, MapTrace Trace, bool High, bool Echo = false);
public readonly record struct MapVote(long Revision, int Seat, MapKey Next);
public sealed record MapConfirmation(long Revision, IReadOnlyList<MapKey> Steps);
public sealed record MapSuggestion(RouteChoice Choice, IReadOnlyList<MapKey> Hints, string Reason, bool NewProposal);

/// <summary>单局单幕。席位未知的公开资源用空值，未入席的来源不计。改票、撤票和改线使用新修订。</summary>
public sealed class MapDecision(int localSeat)
{
    private readonly Dictionary<int, MapKey> ballots = new();
    private readonly Dictionary<int, (MapKey Target, bool High)> signals = new();
    private RouteMap? previous;
    private MapKey? proposal, arrival;
    private MapKey[]? prefix;
    private long observed = -1;

    // 每个修订按席位、来源各采纳一次；同修订允许分批补齐，不从刷新次数推算支持度。
    public MapSuggestion? Update(RouteMap map, long revision, IReadOnlyDictionary<int, RouteSeat?> seats,
        IReadOnlyList<MapObservation>? traces = null, IReadOnlyList<MapVote>? votes = null,
        MapConfirmation? confirmed = null, MapKey? settled = null)
    {
        if (map == null || localSeat < 0 || seats == null || !seats.ContainsKey(localSeat) ||
            revision < 0 || revision < observed) return null;
        bool fresh = revision > observed;
        bool moved = previous != null && previous.Current != map.Current;
        if (moved)
        {
            if (!fresh || settled != map.Current || !previous!.CanStep(previous.Current, map.Current)) return null;
        }
        else if (settled != null && (fresh || settled != arrival)) return null;
        if (confirmed != null && (confirmed.Revision != revision || !map.IsPath(confirmed.Steps) ||
            !fresh && prefix != null && !prefix.SequenceEqual(confirmed.Steps))) return null;
        if (!fresh && prefix != null && !map.IsPath(prefix)) return null;

        if (fresh)
        {
            ballots.Clear();
            signals.Clear();
            prefix = null;
            arrival = settled;
            observed = revision;
        }
        previous = map;
        prefix ??= confirmed?.Steps.ToArray();
        bool Known(int seat) => seat >= 0 && seats.ContainsKey(seat);
        bool Legal(MapKey target) => map.CanStep(map.Current, target);
        foreach (var vote in votes ?? [])
            if (vote.Revision == revision && Known(vote.Seat) && Legal(vote.Next))
                ballots.TryAdd(vote.Seat, vote.Next);
        foreach (var (stamp, trace, high, echo) in traces ?? [])
        {
            if (stamp != revision || echo || trace?.Author is not int author || author == localSeat ||
                !Known(author)) continue;
            if (trace.IsAttributedPrefix && map.IsPath(trace.Prefix))
                signals.TryAdd(author, (trace.Prefix[0], high));
            else if (trace.Local is { } point && point != map.Current && map.Keys.Contains(point))
                signals.TryAdd(author, (point, false));
        }

        var support = ballots.Where(x => Known(x.Key) && Legal(x.Value)).Select(x => x.Value).ToArray();
        var active = signals.Where(x => Known(x.Key)).Select(x => x.Value).ToArray();
        var hints = active.Where(x => !x.High && map.Keys.Contains(x.Target)).Select(x => x.Target).Distinct().ToList();
        int Votes(MapKey key) => support.Count(k => k == key);
        int Paths(MapKey key) => active.Count(s => s.High && s.Target == key);
        // 同票同轨迹数时保留公开规则排序。只承诺首步，后缀随新位置重算。
        var choice = map.RankedChoices(seats, key => (key == prefix?[0], Votes(key), Paths(key))).First();
        var next = choice.Next;
        string decision = moved ? (arrival == proposal ? "按实际落点重算" : "实际改道，按落点重算")
            : proposal == null ? "首次建议" : next == proposal ? "坚持原建议" : "改变建议";
        var reason = $"{choice.Source}。{decision}。";
        if (prefix != null) reason += "优先采用已确认路线。";
        if (support.Distinct().Skip(1).Any()) reason += "公开投票有分歧。";
        reason += $"该步获 {Votes(next)} 票、{Paths(next)} 条高可信轨迹支持，同分依公开规则。{choice.Reason}。";
        if (hints.Count > 0) reason += "低可信轨迹和局部标记仅提示。";
        bool changed = moved || proposal != next;
        proposal = next;
        return new(choice, hints.AsReadOnly(), reason, changed);
    }
}
