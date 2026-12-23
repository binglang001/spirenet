using System;
using System.Collections.Generic;

namespace SpireMultiplayerNet.Coop;

public readonly record struct MapPoint(double X, double Y)
{
    internal bool IsFinite => double.IsFinite(X) && double.IsFinite(Y);
}

// 两套坐标均从左上向右、向下。Origin 是窗口像素偏移，Scroll 是缩放前的画布位移。
// 零滚动、单位缩放时，逻辑宽高分别映射到窗口宽高，滚出窗口的画布点仍可逆。
public readonly record struct MapCanvas(int Act, bool Focused, MapPoint Origin, double Width, double Height,
    int WindowWidth, int WindowHeight, double Zoom, MapPoint Scroll)
{
    public MapPoint? ToScreen(MapPoint point)
    {
        if (!point.IsFinite || point.X < 0 || point.X > Width || point.Y < 0 || point.Y > Height ||
            !TryTransform(out _, out _, out _)) return null;
        return Project(point);
    }

    public MapPoint? ToCanvas(MapPoint screen)
    {
        if (!screen.IsFinite || !TryTransform(out var scale, out var min, out var max) ||
            screen.X < min.X || screen.X > max.X || screen.Y < min.Y || screen.Y > max.Y) return null;

        var point = new MapPoint((screen.X - Origin.X) / scale.X + Scroll.X,
            (screen.Y - Origin.Y) / scale.Y + Scroll.Y);
        if (!point.IsFinite) return null;
        // 已在投影范围内，端点直接还原，内部点仅修正逆运算的舍入误差。
        return new MapPoint(screen.X == min.X ? 0 : screen.X == max.X ? Width : Math.Clamp(point.X, 0, Width),
            screen.Y == min.Y ? 0 : screen.Y == max.Y ? Height : Math.Clamp(point.Y, 0, Height));
    }

    private MapPoint Project(MapPoint point) =>
        new(Origin.X + ProjectAxis(point.X, Scroll.X, Width, WindowWidth),
            Origin.Y + ProjectAxis(point.Y, Scroll.Y, Height, WindowHeight));

    private double ProjectAxis(double value, double scroll, double size, int window)
    {
        // 先乘再除，避免提前舍入比例。若乘积会溢出或损失整轴精度，全轴统一先归一化。
        double offset = value - scroll;
        double maxOffset = Math.Max(Math.Abs(scroll), Math.Abs(size - scroll));
        if (!double.IsFinite(maxOffset * window) || size * window / size != window)
            return offset / size * window * Zoom;
        return offset * window / size * Zoom;
    }

    private bool TryTransform(out MapPoint scale, out MapPoint min, out MapPoint max)
    {
        scale = min = max = default;
        if (Act < 0 || !Focused || !Origin.IsFinite || !Scroll.IsFinite ||
            WindowWidth <= 0 || WindowHeight <= 0 || !double.IsFinite(Width) || Width <= 0 ||
            !double.IsFinite(Height) || Height <= 0 || !double.IsFinite(Zoom) || Zoom <= 0) return false;

        scale = new(WindowWidth / Width * Zoom, WindowHeight / Height * Zoom);
        if (!scale.IsFinite || scale.X <= 0 || scale.Y <= 0) return false;
        min = Project(default);
        max = Project(new(Width, Height));
        return min.IsFinite && max.IsFinite && min.X < max.X && min.Y < max.Y;
    }
}

public sealed record InkPreview(IReadOnlyList<MapPoint> Points)
{
    public string Label => "未同步";
}

public static class Ink
{
    public static InkPreview? Preview(RouteMap? map, IReadOnlyList<MapKey>? steps,
        IReadOnlyDictionary<MapKey, MapPoint>? positions, MapCanvas canvas)
    {
        if (map == null || canvas.Act != map.Current.Act || positions == null ||
            steps == null || !map.IsPath(steps)) return null;

        // 路线只含未来步骤，预览从当前位置起笔，缺任一点均放弃整条。
        var points = new MapPoint[steps.Count + 1];
        for (int i = 0; i < points.Length; i++)
        {
            var key = i == 0 ? map.Current : steps[i - 1];
            if (!positions.TryGetValue(key, out var point) || canvas.ToScreen(point) is not { } screen)
                return null;
            points[i] = screen;
        }
        return new InkPreview(Array.AsReadOnly(points));
    }
}
