using Avalonia;
using Avalonia.Media;

namespace ModFixer.App;

/// <summary>The square of a check box, with a tick that doesn't quite stay inside.</summary>
public sealed class PixelTick : PixelDrawing
{
    public static readonly StyledProperty<bool?> TickedProperty = AvaloniaProperty.Register<PixelTick, bool?>(nameof(Ticked));

    static PixelTick() => AffectsRender<PixelTick>(TickedProperty);

    public bool? Ticked { get => GetValue(TickedProperty); set => SetValue(TickedProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(14 * Pixel, 13 * Pixel);

    public override void Render(DrawingContext context)
    {
        var shaky = Shaky();
        Fill(Brushes.White, 0, 2, 11, 11);
        // Each side is two strokes that don't quite line up.
        int top = shaky.Next(2), left = shaky.Next(2), bottom = shaky.Next(2), right = shaky.Next(2);
        Fill(Brushes.Black, 0, 2, 6, 1);
        Fill(Brushes.Black, 5, 2 + top, 6, 1);
        Fill(Brushes.Black, 0, 12, 5, 1);
        Fill(Brushes.Black, 4, 12 - bottom, 7, 1);
        Fill(Brushes.Black, 0, 2, 1, 6);
        Fill(Brushes.Black, left, 7, 1, 6);
        Fill(Brushes.Black, 10, 2, 1, 6);
        Fill(Brushes.Black, 10 - right, 7, 1, 6);
        if (Ticked != true) return;

        var slip = shaky.Next(2);
        for (var i = 0; i < 3; i++) Fill(Red, 2 + i, 6 + i, 1, 2);
        for (var i = 0; i < 8; i++) Fill(Red, 5 + i, Math.Max(0, 8 - i - (i > 4 ? slip : 0)), 1, 2);

        void Fill(IBrush brush, int x, int y, int width, int height) =>
            context.FillRectangle(brush, new Rect(x * Pixel, y * Pixel, width * Pixel, height * Pixel));
    }

    private static readonly IBrush Red = new SolidColorBrush(Color.FromRgb(237, 28, 36)).ToImmutable();
}
