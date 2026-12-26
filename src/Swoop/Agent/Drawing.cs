using System.Drawing;

namespace Swoop.Agent;

/// <summary>Turns a "draw" line, which speaks of element numbers and screenshot pixels, into a shape on the screen.</summary>
public static class Drawing
{
    const int AroundPadding = 10;

    public static Color ColorOf(string? name) => name?.ToLowerInvariant() switch
    {
        "yellow" => Color.FromArgb(255, 214, 10),
        "green" => Color.FromArgb(48, 209, 88),
        "blue" => Color.FromArgb(76, 141, 255),
        "white" => Color.White,
        "orange" => Color.FromArgb(255, 149, 0),
        "purple" => Color.FromArgb(191, 90, 242),
        "pink" => Color.FromArgb(255, 55, 140),
        "black" => Color.FromArgb(20, 20, 24),
        _ => Color.FromArgb(255, 69, 58),   // red
    };

    public static Shape? ToShape(DrawAction draw, Observation view, out string why)
    {
        why = "";
        var shot = view.Shot;
        var targets = draw.Points;
        var bounds = new Rectangle?[targets.Count];
        var points = new Point[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            if (targets[i].ElementId is int id)
            {
                if (view.Element(id) is not { } element) { why = $"no element {id} in that view"; return null; }
                (bounds[i], points[i]) = (element.Bounds, element.Center);
            }
            else if (shot != null && targets[i].ImagePoint is { } p)
            {
                // A little outside the picture is still meant: keep it on the edge.
                points[i] = shot.ToScreen(new Point(Math.Clamp(p.X, 0, shot.ImageSize.Width - 1), Math.Clamp(p.Y, 0, shot.ImageSize.Height - 1)));
            }
            else { why = "there is no screenshot to take a point from"; return null; }
        }

        var color = ColorOf(draw.Color);
        switch (draw.Kind)
        {
            case ShapeKind.Circle or ShapeKind.Box or ShapeKind.Highlight when targets.Count == 1:
                if (bounds[0] is { } around)
                {
                    // An ellipse needs more room than a box to clear the corners.
                    var x = draw.Kind == ShapeKind.Circle ? Math.Max(AroundPadding, around.Width / 6) : draw.Kind == ShapeKind.Box ? 6 : 0;
                    var y = draw.Kind == ShapeKind.Circle ? Math.Max(AroundPadding, around.Height / 3) : draw.Kind == ShapeKind.Box ? 6 : 0;
                    around.Inflate(x, y);
                    return new Shape(draw.Kind, [around.Location, new(around.Right, around.Bottom)], color);
                }
                if (draw.Kind != ShapeKind.Circle) { why = "give two corners"; return null; }
                var radius = draw.Radius ?? 30;
                if (shot != null) radius = (int)Math.Round(radius * (double)shot.Bounds.Width / shot.ImageSize.Width);
                radius = Math.Max(6, radius);
                return new Shape(draw.Kind, [new(points[0].X - radius, points[0].Y - radius), new(points[0].X + radius, points[0].Y + radius)], color);
            case ShapeKind.Circle or ShapeKind.Box or ShapeKind.Highlight when targets.Count == 2:
                return new Shape(draw.Kind, points, color);
            case ShapeKind.Arrow or ShapeKind.Line when targets.Count == 2:
                // Stop at an element's edge rather than covering it.
                var from = bounds[0] is { } a ? Edge(a, points[1]) : points[0];
                var to = bounds[1] is { } b ? Edge(b, points[0]) : points[1];
                return new Shape(draw.Kind, [from, to], color);
            case ShapeKind.Path when targets.Count >= 2:
                return new Shape(draw.Kind, points, color);
            case ShapeKind.Text when targets.Count == 1 && !string.IsNullOrWhiteSpace(draw.Text):
                var at = bounds[0] is { } label ? new Point(label.Left, label.Bottom + 8) : points[0];
                return new Shape(draw.Kind, [at], color, draw.Text);
            default:
                why = "wrong number of points for that shape";
                return null;
        }
    }

    /// <summary>Where the line from the middle of a box towards a point leaves the box, a few pixels out.</summary>
    static Point Edge(Rectangle box, Point towards)
    {
        box.Inflate(8, 8);
        double cx = box.X + box.Width / 2.0, cy = box.Y + box.Height / 2.0, dx = towards.X - cx, dy = towards.Y - cy;
        if (dx == 0 && dy == 0) return towards;
        var t = Math.Min(dx == 0 ? double.MaxValue : box.Width / 2.0 / Math.Abs(dx), dy == 0 ? double.MaxValue : box.Height / 2.0 / Math.Abs(dy));
        t = Math.Min(t, 1);
        return new Point((int)Math.Round(cx + dx * t), (int)Math.Round(cy + dy * t));
    }
}
