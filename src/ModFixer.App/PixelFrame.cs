using Avalonia;
using Avalonia.Media;

namespace ModFixer.App;

/// <summary>A box outlined with a shaky one-pixel Paint pencil, at any size. <see cref="Talking"/> makes it a speech bubble.</summary>
public sealed class PixelFrame : PixelDrawing
{
    public static readonly StyledProperty<bool> TalkingProperty = AvaloniaProperty.Register<PixelFrame, bool>(nameof(Talking));

    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<PixelFrame, IBrush?>(nameof(Fill), Brushes.White);

    static PixelFrame() => AffectsRender<PixelFrame>(TalkingProperty, FillProperty);

    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    /// <summary>Gives the box a tail that points at the mascot on its left.</summary>
    public bool Talking { get => GetValue(TalkingProperty); set => SetValue(TalkingProperty, value); }

    public override void Render(DrawingContext context)
    {
        int right = (int)Bounds.Width / Pixel - 3, bottom = (int)Bounds.Height / Pixel - 3;
        if (right < 8 || bottom < (Talking ? 90 : 8)) return;
        var shaky = Shaky();
        var points = new List<(int X, int Y)>();

        Edge(2, right, x => (x, 2 + shaky.Next(2)));
        Edge(2, bottom, y => (right - shaky.Next(2), y));
        Edge(right, 2, x => (x, bottom - shaky.Next(2)));
        if (Talking)
        {
            Edge(bottom, 62, y => (2 + shaky.Next(2), y));
            for (var i = 0; i <= 12; i++) points.Add((2 - i, 62 - i));     // down to the tip...
            for (var i = 12; i >= 0; i--) points.Add((2 - i, 50 - (12 - i) / 3)); // ...and back
            Edge(46, 2, y => (2 + shaky.Next(2), y));
        }
        else Edge(bottom, 2, y => (2 + shaky.Next(2), y));

        // Pixels have no diagonals: every step goes sideways first, then up or down.
        var outline = new StreamGeometry();
        using (var pen = outline.Open())
        {
            pen.BeginFigure(At(points[0].X, points[0].Y), true);
            for (var i = 1; i <= points.Count; i++)
            {
                var (from, to) = (points[i - 1], points[i % points.Count]);
                pen.LineTo(At(to.X, from.Y));
                pen.LineTo(At(to.X, to.Y));
            }
            pen.EndFigure(true);
        }
        context.DrawGeometry(Fill, new Pen(Brushes.Black, Pixel, lineCap: PenLineCap.Square), outline);

        static Point At(int x, int y) => new(x * Pixel, y * Pixel);

        // A line nobody can hold straight: it slips by a pixel every now and then.
        void Edge(int from, int to, Func<int, (int, int)> place)
        {
            for (var at = from; from < to ? at < to : at > to; at += Math.Sign(to - from) * shaky.Next(14, 46)) points.Add(place(at));
        }
    }
}
