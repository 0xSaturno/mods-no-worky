using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ModFixer.App;

/// <summary>Something drawn in code with a Paint pencil, wobbling in step with the <see cref="Doodle"/>s.</summary>
public abstract class PixelDrawing : Decorator
{
    protected const int Pixel = 2; // one pencil pixel, the same size as in the title and the buttons

    private int _frame;

    protected PixelDrawing() => RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);

    /// <summary>The unsteady hand: the same three drawings in turn, whatever the size.</summary>
    protected Random Shaky() => new(_frame);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Doodle.Clock.Tick += NextFrame;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Doodle.Clock.Tick -= NextFrame;
        base.OnDetachedFromVisualTree(e);
    }

    private void NextFrame(object? sender, EventArgs e)
    {
        _frame = (_frame + 1) % 3;
        InvalidateVisual();
    }
}
