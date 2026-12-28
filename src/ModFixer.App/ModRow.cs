using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Media;
using ModFixer.Core;

namespace ModFixer.App;

/// <summary>One mod as the list shows it.</summary>
public sealed class ModRow(ModReport report) : INotifyPropertyChanged
{
    private bool _ticked = report.State is ModState.Broken or ModState.Outdated;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ModReport Report => report;
    public string Name => ShortName(report.Name);
    /// <summary>A mod's name without the load-order ending every mod has (_9999999_P).</summary>
    public static string ShortName(string name) => Regex.Replace(name, "_9+_P$", "", RegexOptions.IgnoreCase);

    public string Path => report.UtocPath;
    public bool CanFix => report.State is ModState.Broken or ModState.Outdated or ModState.Optional;
    public bool CanUndo => File.Exists(report.FixUtoc);
    public string Notes => string.Join("\n", (report.Guesses.Count == 0 ? [] : new[] { "Missing: " + string.Join(", ", report.Guesses.Select(g => g.From[(g.From.LastIndexOf('/') + 1)..]).Distinct()) }).Concat(report.Notes));
    public bool HasNotes => Notes.Length > 0;
    public bool HasDetails => report.Repoints.Count + report.OldFiles.Count + report.Guesses.Count > 0;

    /// <summary>Everything a fix would change, as text for a mod maker who rather changes the mod itself.</summary>
    public string Details
    {
        get
        {
            var text = new StringBuilder(report.Name).AppendLine();
            Add("The game's materials don't use these textures of yours any more. Include the game's current materials in your mod and point them at your textures again. Don't rename your textures to the game's new ones: other skins use those too.",
                report.Repoints.Where(r => !r.InMod), "the game now uses");
            Add("Your own materials ask for textures the game deleted. Point them at the new ones.", report.Repoints.Where(r => r.InMod), "use instead");
            Add("Your own materials ask for textures that are neither in your mod nor in the game. Pack them, or use the game's own.", report.Guesses, "probably meant");
            if (report.OldFiles.Count > 0)
                text.AppendLine().AppendLine("These files were made for an older version of the game. It reads them wrong now, which can crash it. Make them again from the game's current files, or leave them out.")
                    .AppendLine().AppendJoin(Environment.NewLine, report.OldFiles.Select(f => f.Package)).AppendLine();
            if (report.Notes.Count > 0) text.AppendLine().AppendLine("Also:").AppendJoin(Environment.NewLine, report.Notes.Select(n => "- " + n)).AppendLine();
            return text.ToString();

            void Add(string what, IEnumerable<Repoint> edits, string now)
            {
                var textures = edits.GroupBy(r => (r.From, r.To)).ToList();
                if (textures.Count > 0) text.AppendLine().AppendLine(what);
                foreach (var texture in textures)
                {
                    text.AppendLine().AppendLine(texture.Key.From).AppendLine($"  {now}: {texture.Key.To}").AppendLine("  materials to fix:");
                    foreach (var material in texture.Select(r => r.Package).Distinct()) text.AppendLine($"    {material}");
                }
            }
        }
    }

    public bool Ticked
    {
        get => _ticked;
        set
        {
            _ticked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Ticked)));
        }
    }

    public string Status => report.State switch
    {
        ModState.Broken when report.OldFiles.Count > 0 => $"Broken: {report.OldFiles.Count} of its files are too old and can crash the game.",
        ModState.Broken => $"Broken: {report.Repoints.Select(r => r.Id).Distinct().Count()} materials use the wrong textures.",
        ModState.Outdated when report.Repoints.Count + report.OldFiles.Count == 0 => "Its fix isn't needed any more. FIX removes it.",
        ModState.Outdated => "Its fix is outdated. FIX rebuilds it.",
        ModState.TooOld => "Some of its files are too old: they may crash the game or not work. Only its maker can fix that.",
        ModState.OldShaders => "Parts of it may look wrong (grey checkers). Only its maker can fix that.",
        ModState.Optional when report.Guesses.Count == 0 => "Only lost some fine surface detail. Fixing it is optional.",
        ModState.Optional => "Some of its textures are missing. Tick it to try the game's own ones.",
        ModState.Fixed => "Fixed!",
        ModState.Unreadable => "Can't read this one.",
        _ => "Might be missing something:"
    };

    public IBrush Color => report.State switch
    {
        ModState.Broken or ModState.Outdated or ModState.TooOld => Brushes.Firebrick,
        ModState.Optional or ModState.OldShaders => Brushes.SaddleBrown,
        ModState.Fixed => Brushes.DarkGreen,
        _ => Brushes.DimGray
    };
}
