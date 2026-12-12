using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace ModFixer.App;

/// <summary>
/// Shows <c>doodles/{Drawing}.1.png, .2.png, …</c> in turn, so badly traced copies of one drawing wobble.
/// One picture is enough; a missing drawing leaves an empty space, never an error.
/// </summary>
public sealed class Doodle : Image
{
    public static readonly StyledProperty<string> DrawingProperty = AvaloniaProperty.Register<Doodle, string>(nameof(Drawing), "");

    private static readonly Dictionary<string, Bitmap[]> Loaded = [];
    internal static readonly DispatcherTimer Clock = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private int _frame;

    public string Drawing { get => GetValue(DrawingProperty); set => SetValue(DrawingProperty, value); }

    public static bool Wobble { get => Clock.IsEnabled; set => Clock.IsEnabled = value; }

    protected override Type StyleKeyOverride => typeof(Image);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != DrawingProperty) return;
        _frame = 0; // a pose starts at its first picture
        ShowFrame();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Clock.Tick += NextFrame;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Clock.Tick -= NextFrame;
        base.OnDetachedFromVisualTree(e);
    }

    private void NextFrame(object? sender, EventArgs e)
    {
        _frame++;
        ShowFrame();
    }

    private void ShowFrame()
    {
        if (!Loaded.TryGetValue(Drawing, out var frames)) Loaded[Drawing] = frames = Load(Drawing);
        Source = frames.Length == 0 ? null : frames[_frame % frames.Length];
    }

    /// <summary>The drawings are inside the app; one in a "doodles" folder next to it wins, so anybody can draw their own.</summary>
    private static Bitmap[] Load(string drawing)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "doodles");
        var own = File.Exists(Path.Combine(folder, $"{drawing}.1.png"));
        var frames = new List<Bitmap>();
        for (var i = 1; ; i++)
        {
            var name = $"{drawing}.{i}.png";
            var builtIn = new Uri($"avares://{typeof(Doodle).Assembly.GetName().Name}/doodles/{name}");
            if (own ? !File.Exists(Path.Combine(folder, name)) : !AssetLoader.Exists(builtIn)) return [.. frames];
            try
            {
                using var picture = own ? File.OpenRead(Path.Combine(folder, name)) : AssetLoader.Open(builtIn);
                frames.Add(new Bitmap(picture));
            }
            catch (Exception) { /* not a picture: skip that frame */ }
        }
    }
}
