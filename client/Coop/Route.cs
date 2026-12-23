using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

public readonly record struct MapKey(int Act, int Row, int Column);
public readonly record struct RouteEdge(MapKey From, MapKey To);
public enum Room { Unknown, Rest, Shop, Combat, Elite, Treasure }

public readonly record struct RouteNode(MapKey Key, Room Kind = Room.Unknown, bool Revealed = true,
    int? Price = null, bool Blocked = false, bool IsEnd = false);
public readonly record struct RouteSeat(int? Hp = null, int? MaxHp = null, int? Gold = null,
    int? Potions = null, bool? NeedsPurchase = null, Room? Preferred = null);
public readonly record struct RouteScore(long Recovery, long Risk, long Gain, long Preference);

public sealed record RouteChoice(IReadOnlyList<MapKey> Steps, RouteScore Score)
{
    public MapKey Next => Steps[0];
    public string Source => "规则演示 · 公开地图与逐席公开信息";
    public string Reason => $"恢复机会 {Score.Recovery}，风险 {Score.Risk}，收益机会 {Score.Gain}，偏好匹配 {Score.Preference}";
}

public sealed class RouteMap
{
    private readonly Dictionary<MapKey, RouteNode> rooms = new();
    private readonly Dictionary<MapKey, HashSet<MapKey>> exits = new();
    private readonly List<MapKey> reverse = new();

    public MapKey Current { get; }
    public IReadOnlyCollection<MapKey> Keys => rooms.Keys;

    private RouteMap(MapKey current) => Current = current;

    public static RouteMap? Create(IEnumerable<RouteNode>? nodes, IEnumerable<RouteEdge>? edges, MapKey current)
    {
        if (nodes == null || edges == null) return null;
        var map = new RouteMap(current);
        var degree = new Dictionary<MapKey, int>();
        foreach (var node in nodes)
        {
            var key = node.Key;
            if (key.Act < 0 || key.Act != current.Act || key.Row < 0 || key.Column < 0 ||
                !degree.TryAdd(key, 0)) return null;
            var kind = node.Revealed && Enum.IsDefined(node.Kind) ? node.Kind : Room.Unknown;
            map.rooms.Add(key, node with { Kind = kind, Price = kind == Room.Shop ? node.Price : null });
            map.exits.Add(key, []);
        }
        if (!map.rooms.TryGetValue(current, out var start) || start.Blocked || start.IsEnd) return null;
        foreach (var (from, to) in edges)
        {
            if (!degree.ContainsKey(from) || !degree.ContainsKey(to) || map.rooms[from].IsEnd ||
                !map.exits[from].Add(to)) return null;
            degree[to]++;
        }

        // 先核验整张图，再裁剪当前位置以外、禁行或到不了公开终点的分支。
        var queue = new Queue<MapKey>(degree.Keys.Where(k => degree[k] == 0));
        var reachable = new HashSet<MapKey> { current };
        while (queue.TryDequeue(out var key))
        {
            map.reverse.Add(key);
            foreach (var next in map.exits[key])
            {
                if (reachable.Contains(key) && !map.rooms[next].Blocked) reachable.Add(next);
                if (--degree[next] == 0) queue.Enqueue(next);
            }
        }
        if (map.reverse.Count != degree.Count) return null;
        map.reverse.Reverse();
        foreach (var key in map.reverse)
        {
            var options = map.exits[key];
            options.RemoveWhere(next => !reachable.Contains(next));
            if (options.Count == 0 && !map.rooms[key].IsEnd) reachable.Remove(key);
            if (!reachable.Contains(key))
            {
                map.rooms.Remove(key);
                map.exits.Remove(key);
            }
        }
        map.reverse.RemoveAll(key => !reachable.Contains(key));
        return reachable.Contains(current) ? map : null;
    }

    public bool CanStep(MapKey from, MapKey to) =>
        exits.TryGetValue(from, out var options) && options.Contains(to);

    // 路径从当前位置的下一步开始，允许只给出前缀。
    public bool IsPath(IReadOnlyList<MapKey>? steps)
    {
        if (steps == null || steps.Count == 0) return false;
        var from = Current;
        foreach (var to in steps)
        {
            if (!CanStep(from, to)) return false;
            from = to;
        }
        return true;
    }

    public IReadOnlyList<RouteChoice> Recommend(IReadOnlyDictionary<int, RouteSeat?>? seats) =>
        RankedChoices(seats).Take(2).ToList();

    internal IEnumerable<RouteChoice> RankedChoices(IReadOnlyDictionary<int, RouteSeat?>? seats,
        Func<MapKey, (bool Confirmed, int Votes, int Paths)>? support = null)
    {
        var team = seats?.Where(s => s.Key >= 0 && s.Value.HasValue)
            .Select(s => s.Value.GetValueOrDefault()).ToArray() ?? [];
        var scores = new Dictionary<MapKey, RouteScore>();
        var suffix = new Dictionary<MapKey, MapKey>();
        (long, long, long, long, int, int) Rank(MapKey key)
        {
            var score = scores[key];
            return (-score.Recovery, score.Risk, -score.Gain, -score.Preference, key.Row, key.Column);
        }

        // 同一首步只保留最佳后缀。各节点累计的是公开机会，不假设已购物或已恢复。
        foreach (var key in reverse)
        {
            if (key == Current) continue;
            RouteScore score = default;
            if (exits[key].Count > 0)
            {
                var best = exits[key].MinBy(Rank);
                suffix.Add(key, best);
                score = scores[best];
            }
            scores[key] = Include(rooms[key], team, score);
        }
        // 所有合法首步都参与排序，只为实际取用的候选展开后缀。
        var ranked = support == null ? exits[Current].OrderBy(Rank)
            : exits[Current].OrderByDescending(support).ThenBy(Rank);
        foreach (var next in ranked)
        {
            var path = new List<MapKey> { next };
            while (suffix.TryGetValue(path[^1], out var step)) path.Add(step);
            yield return new(path.AsReadOnly(), scores[next]);
        }
    }

    private static RouteScore Include(RouteNode node, RouteSeat[] team, RouteScore tail)
    {
        var (recovery, risk, gain, preference) = tail;
        var kind = node.Kind;
        // 未揭示房间仅计不确定性，不推断具体战斗、收益或席位偏好。
        if (kind == Room.Unknown) return tail with { Risk = risk + 1 };
        if (kind == Room.Treasure) gain++;
        if (kind == Room.Combat) risk++;
        if (kind == Room.Elite) risk += 2;
        foreach (var seat in team)
        {
            if (kind == Room.Rest && seat.Hp >= 0 && seat.Hp < seat.MaxHp) recovery++;
            if (kind is Room.Combat or Room.Elite && seat.Potions == 0) risk++;
            if (kind == Room.Shop)
            {
                if (!(node.Price > 0 && seat.Gold >= node.Price)) continue;
                if (seat.NeedsPurchase == true) gain++;
            }
            if (seat.Preferred == kind) preference++;
        }
        return new(recovery, risk, gain, preference);
    }
}
