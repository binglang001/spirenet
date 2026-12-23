using System;
using System.Collections.Generic;

namespace SpireMultiplayerNet.Coop;

public sealed class MapTrace
{
    public IReadOnlyList<MapKey> Prefix { get; }
    public MapKey? Local { get; }
    public int? Author { get; }
    public bool IsAttributedPrefix => Author.HasValue && Prefix.Count > 0;

    private MapTrace(List<MapKey> prefix, MapKey? local, int? author)
    {
        Prefix = prefix.AsReadOnly();
        Local = local;
        Author = author;
    }

    private readonly record struct Part(RouteEdge Edge, double Start, double End, double Length, bool Reverse);

    // 每次只处理同一来源的分笔。输入为屏幕坐标，节点位置和半径均为画布单位。
    public static MapTrace? Match(RouteMap? map, IReadOnlyDictionary<MapKey, MapPoint>? positions,
        MapCanvas canvas, IReadOnlyList<IReadOnlyList<MapPoint>>? strokes,
        double radius, int? author, int localSeat)
    {
        if (map == null || positions == null || strokes == null || strokes.Count == 0 ||
            canvas.Act != map.Current.Act || !(radius > 0) || !double.IsFinite(radius * 2) ||
            author < 0 || localSeat < 0 || author == localSeat) return null;
        foreach (var key in map.Keys)
            if (!positions.TryGetValue(key, out var point) || canvas.ToScreen(point) == null) return null;

        var parts = new List<Part>();
        foreach (var stroke in strokes)
        {
            if (stroke == null) return null;
            var points = new List<MapPoint>();
            foreach (var pixel in stroke)
            {
                if (canvas.ToCanvas(pixel) is not { } point) return null;
                if (points.Count == 0 || Distance(points[^1], point) > radius / 8) points.Add(point);
            }
            if (points.Count < 2) return null;
            if (Distance(points[0], points[^1]) <= radius / 2)
            {
                if (strokes.Count != 1) return null;
                MapKey? target = null;
                foreach (var key in map.Keys)
                {
                    if (!Circles(points, positions[key], radius)) continue;
                    if (target != null || key == map.Current) return null;
                    target = key;
                }
                return target == null ? null : new MapTrace([], target, author);
            }

            // 同一节点附近的连续采样只保留一个锚点。没有命中节点的端点仍需匹配边。
            var knots = new List<(int Index, MapKey? Node)>();
            MapKey? previous = null;
            for (int i = 0; i < points.Count; i++)
            {
                MapKey? hit = null;
                foreach (var key in map.Keys)
                {
                    if (Distance(points[i], positions[key]) > radius) continue;
                    if (hit != null) return null;
                    hit = key;
                }
                if (i == 0 || hit != null && hit != previous) knots.Add((i, hit));
                else if (i == points.Count - 1)
                {
                    if (hit == null) knots.Add((i, null));
                    else knots[^1] = (i, hit);
                }
                previous = hit;
            }
            if (knots.Count < 2) return null;
            for (int i = 1; i < knots.Count; i++)
            {
                var (first, from) = knots[i - 1];
                var (last, to) = knots[i];
                Part? match = null;
                foreach (var a in Candidates(from, map))
                foreach (var b in Candidates(to, map))
                {
                    bool reverse = !map.CanStep(a, b);
                    if (reverse && !map.CanStep(b, a)) continue;
                    var edge = reverse ? new RouteEdge(b, a) : new RouteEdge(a, b);
                    if (Fit(points, first, last, positions, edge, reverse, radius) is not { } part) continue;
                    if (match != null) return null;
                    match = part;
                }
                if (match is not { } found || parts.Count > 0 && parts[0].Reverse != found.Reverse) return null;
                parts.Add(found);
            }
        }

        if (parts[0].Reverse) parts.Reverse();
        var steps = new List<MapKey>();
        bool complete = parts[0].Edge.From == map.Current;
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (i > 0 && parts[i - 1].Edge.To != part.Edge.From) return null;
            double end = part.End;
            // 分笔只桥接同一条边上的小断口，不能凭两端的短划补出整条边。
            while (i + 1 < parts.Count && parts[i + 1].Edge == part.Edge)
            {
                var next = parts[++i];
                if (next.Start < end - radius / 2 || next.Start > end + radius * 2) return null;
                end = next.End;
            }
            complete &= part.Start <= radius && end >= part.Length - radius;
            steps.Add(part.Edge.To);
        }
        return complete && map.IsPath(steps)
            ? new MapTrace(steps, null, author)
            : new MapTrace([], steps[^1], author);
    }

    private static IReadOnlyCollection<MapKey> Candidates(MapKey? node, RouteMap map) =>
        node.HasValue ? [node.Value] : map.Keys;

    // 投影沿有向边计距，倒画从末点开始检查。所有点都须贴边且不明显回退。
    private static Part? Fit(List<MapPoint> points, int first, int last,
        IReadOnlyDictionary<MapKey, MapPoint> positions, RouteEdge edge, bool reverse, double radius)
    {
        var a = positions[edge.From];
        var b = positions[edge.To];
        double length = Distance(a, b);
        if (!double.IsFinite(length) || length <= 2 * radius) return null;
        double dx = (b.X - a.X) / length, dy = (b.Y - a.Y) / length;
        double start = 0, end = 0, furthest = 0;
        for (int i = first; i <= last; i++)
        {
            var point = points[reverse ? last - (i - first) : i];
            double along = (point.X - a.X) * dx + (point.Y - a.Y) * dy;
            if (!double.IsFinite(along)) return null;
            end = Math.Clamp(along, 0, length);
            var nearest = new MapPoint(a.X + dx * end, a.Y + dy * end);
            if (Distance(point, nearest) > radius || end < furthest - radius / 2) return null;
            furthest = Math.Max(furthest, end);
            if (i == first) start = end;
        }
        return end - start > radius ? new Part(edge, start, end, length, reverse) : null;
    }

    // 围绕唯一节点近似同向转一圈，排除穿心、原地抖动和来回描画。
    private static bool Circles(List<MapPoint> points, MapPoint center, double radius)
    {
        if (points.Count < 5) return false;
        double previous = 0, turn = 0, travel = 0;
        for (int i = 0; i < points.Count; i++)
        {
            var point = points[i];
            double distance = Distance(point, center);
            if (distance < radius / 3 || distance > 2 * radius) return false;
            double angle = Math.Atan2(point.Y - center.Y, point.X - center.X);
            if (i > 0)
            {
                double delta = Math.IEEERemainder(angle - previous, Math.Tau);
                if (Math.Abs(delta) > Math.PI * 2 / 3) return false;
                turn += delta;
                travel += Math.Abs(delta);
            }
            previous = angle;
        }
        return Math.Abs(Math.Abs(turn) - Math.Tau) <= Math.PI / 4 && travel <= Math.Tau + Math.PI / 4;
    }

    private static double Distance(MapPoint a, MapPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);
}
