using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using ModFixer.Core;

namespace ModFixer.App;

public sealed partial class MainWindow : Window
{
    private readonly TextureTable _table = TextureTable.LoadBuiltIn();
    private string? _paks;
    private string? _mods;
    private IReadOnlyList<ModReport> _reports = [];
    private bool _scanned;
    private bool _sure;
    private CancellationTokenSource _chat = new();
    private TaskCompletionSource _skip = new();
    private int _line;

    // What the mascot says until the first scan. The first few greet, the rest nag, and after the last one she scans herself.
    private const int Nagging = 6;
    private static readonly (string Pose, string Text)[] Lines =
    [
        ("wave", "Oh, hi! I'm Luna. I fix mods."),
        ("smug", "So your mods broke, and waiting for the modder to fix them was just too much, huh?"),
        ("laugh", "Lazy AND impatient! HAHAHA!"),
        ("bored", "I'm not gonna explain how this works, 'cause you're not gonna listen anyway."),
        ("smug", "And my patches can break when the game updates. Come back to me and I'll repair them, or go cry somewhere else."),
        ("point", "Just press the yellow button. It says SCAN. You can read, right?"),
        ("bored", "Still no scan? It's ONE button."),
        ("smug", "Too impatient to wait for the modder, too lazy to click a button. Impressive."),
        ("bored", "The modder would've been done by now."),
        ("laugh", "You downloaded a tool to avoid work and now you won't use it!"),
        ("point", "Down there. Yellow. Big letters. I drew it myself."),
        ("bored", "Take your time. Oh wait, you can't.\nI-m-p-a-t-i-e-n-t, remember?"),
        ("smug", "Fine. If you're really that LAZY, I'll run the scan myself."),
    ];

    // The previewer needs a constructor without arguments.
    public MainWindow() : this(null) { }

    /// <param name="modsFolder">A folder dropped on the exe, instead of the game's own ~mods.</param>
    public MainWindow(string? modsFolder)
    {
        InitializeComponent();
        Doodle.Wobble = true;
        ShowMods();
        if (GameLocator.Detect() is { } install) UseFolders(GameLocator.PaksDir(install.Root), Directory.Exists(modsFolder) ? modsFolder : GameLocator.DefaultModsFolder(install.Root));
        else Say("sad", "I can't find Marvel Rivals. Press \"change mods folder\" and pick your ~mods folder.");
    }

    private void UseFolders(string paks, string mods)
    {
        (_paks, _mods) = (paks, mods);
        FolderText.Text = mods;
        (_reports, _scanned) = ([], false);
        ShowMods();
        Say("idle", "Press SCAN to look through your mods.");
        Chat(FixesNeedChecking());
    }

    private async void OnScan(object? sender, RoutedEventArgs e) => await ScanMods();

    private async Task ScanMods()
    {
        var progress = new Progress<string>(name => StatusText.Text = $"Looking at {ModRow.ShortName(name)}"); // made here so it reports on the UI thread
        await Work("Looking at your mods...", game =>
        {
            Scan(game, progress);
            return null;
        });
    }

    private async void OnFix(object? sender, RoutedEventArgs e)
    {
        var chosen = Rows.Where(r => r is { CanFix: true, Ticked: true }).Select(r => r.Report).ToList();
        if (chosen.Count == 0)
        {
            Say("idle", "Tick at least one mod first.");
            return;
        }
        await Work("Fixing...", game =>
        {
            var problems = new List<string>();
            var written = 0;
            foreach (var mod in chosen)
            {
                try
                {
                    var result = ModRepairer.Repair(mod, _reports, game);
                    if (result.FixUtoc is not null || result.Problems.Count == 0) written++;
                    problems.AddRange(result.Problems.Select(p => $"{ModRow.ShortName(mod.Name)}: {p}"));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) // one odd mod must not stop the others
                {
                    problems.Add($"{ModRow.ShortName(mod.Name)}: {ex.Message}");
                }
            }
            Scan(game);
            return (problems.Count == 0, $"Fixed {written} of {chosen.Count}. Restart the game if it's open." + string.Concat(problems.Select(p => "\n" + p)));
        });
    }

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        var tick = !AllTicked;
        foreach (var row in Rows.Where(r => r.CanFix)) row.Ticked = tick;
    }

    private bool AllTicked => Rows.Where(r => r.CanFix).All(r => r.Ticked);

    private void ShowSelectAll()
    {
        SelectAllButton.IsVisible = Rows.Count(r => r.CanFix) > 1;
        SelectAllButton.Content = AllTicked ? "select none" : "select all";
    }

    private async void OnCopyDetails(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ModRow row } button || Clipboard is null) return;
        try
        {
            await Clipboard.SetTextAsync(row.Details);
            StatusText.Text = $"Copied what to fix in {row.Name}.";
        }
        catch (Exception ex) // another program can be holding the clipboard
        {
            StatusText.Text = $"Couldn't copy: {ex.Message}";
            return;
        }
        button.Content = "copied!";
        await Task.Delay(1500);
        button.Content = "copy details";
    }

    private async void OnUndo(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ModRow row) return;
        await Work("Undoing...", game =>
        {
            ModRepairer.Remove(row.Report.FixUtoc);
            Scan(game);
            return (!_reports.Any(IsBad), $"Removed the fix for {row.Name}.");
        });
    }

    private async void OnUndoAll(object? sender, RoutedEventArgs e)
    {
        // Asks once, on the button itself.
        if (!_sure)
        {
            _sure = true;
            UndoAllButton.Content = "really undo all?";
            return;
        }
        await Work("Undoing everything...", game =>
        {
            var removed = 0;
            var fixes = ModRepairer.FindFixes(_mods!);
            foreach (var fix in fixes)
            {
                try
                {
                    ModRepairer.Remove(fix);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the game keeps its mods open while it runs
            }
            Scan(game);
            return (removed == fixes.Count && !_reports.Any(IsBad),
                $"Removed {removed} of {fixes.Count} fixes." + (removed < fixes.Count ? " The rest are in use: close the game and try again." : ""));
        });
    }

    private async void OnPickFolder(object? sender, RoutedEventArgs e)
    {
        _chat.Cancel(); // or she gets impatient and scans the old folder meanwhile
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Pick your mods folder" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } mods)
        {
            if (_paks is not null && !_scanned) Chat(false);
            return;
        }
        // Mods live somewhere under the game's Paks folder; a folder elsewhere still works once the game itself was found.
        for (var folder = new DirectoryInfo(mods); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "global.utoc")))
            {
                UseFolders(folder.FullName, mods);
                return;
            }
        if (_paks is not null) UseFolders(_paks, mods);
        else Say("sad", "That folder isn't inside Marvel Rivals. Pick the ~mods folder in the game's Paks folder.");
    }

    private void OnWobble(object? sender, RoutedEventArgs e) => Doodle.Wobble = WobbleBox.IsChecked == true;

    private IEnumerable<ModRow> Rows => ModList.ItemsSource as IEnumerable<ModRow> ?? [];

    /// <summary>Runs a job off the UI thread with the game's files open, then lets go of all that memory.</summary>
    /// <param name="job">Returns what to say afterwards, or null for the usual summary.</param>
    private async Task Work(string doing, Func<GamePaks, (bool Happy, string Text)?> job)
    {
        if (_paks is null || _mods is null || !Directory.Exists(_mods))
        {
            Say("sad", "Pick your mods folder first.");
            return;
        }
        ScanButton.IsEnabled = FixButton.IsEnabled = UndoAllButton.IsEnabled = FolderButton.IsEnabled = ModList.IsEnabled = false;
        _chat.Cancel();
        EmptyText.Text = "";
        Say("work", GamePaks.NeedsOodle ? "Downloading Oodle, needed to read the game's files. This happens only once..." : doing);
        try
        {
            var paks = _paks;
            var said = await Task.Run(() =>
            {
                using var game = new GamePaks(paks);
                return job(game);
            });
            ShowMods();
            var (happy, text) = said ?? (!_reports.Any(IsBad), Summary());
            Say(happy ? "happy" : "sad", text);
        }
        catch (Exception ex)
        {
            ShowMods();
            Say("sad", $"That didn't work: {ex.Message}");
        }
        finally
        {
            ScanButton.IsEnabled = UndoAllButton.IsEnabled = FolderButton.IsEnabled = ModList.IsEnabled = true;
            FixButton.IsEnabled = Rows.Any(r => r.CanFix);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive);
        }
    }

    private static bool IsBad(ModReport mod) => mod.State is ModState.Broken or ModState.Outdated;

    private string Summary()
    {
        int Count(ModState state) => _reports.Count(r => r.State == state);
        var (outdated, broken) = (Count(ModState.Outdated), Count(ModState.Broken));
        if (outdated + broken == 0) return Count(ModState.OldShaders) + Count(ModState.TooOld) == 0 ? $"All {_reports.Count} mods are fine!" : "Nothing left for me to fix.";
        var parts = new List<string>();
        if (outdated > 0) parts.Add(outdated == 1 ? "1 fix is outdated." : $"{outdated} fixes are outdated.");
        if (broken > 0) parts.Add(broken == 1 ? "1 mod is broken." : $"{broken} mods are broken.");
        parts.Add(broken == 0 ? "Press FIX to rebuild." : "Press FIX.");
        return string.Join(" ", parts);
    }

    private void Scan(GamePaks game, IProgress<string>? progress = null)
    {
        _reports = ModScanner.Scan(_mods!, game, _table, progress);
        _scanned = true;
        // A fix's date says when it was last known to be good; see FixesNeedChecking.
        foreach (var fix in _reports.Where(r => r.State != ModState.Outdated).Select(r => r.FixUtoc).Where(File.Exists))
            try { File.SetLastWriteTimeUtc(fix, DateTime.UtcNow); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // then it asks for one scan too many
    }

    /// <summary>The game changed after a fix was last checked. Only compares dates, so it can be told before any scan.</summary>
    private bool FixesNeedChecking()
    {
        try
        {
            return ModRepairer.FindFixes(_mods!).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MaxValue).Min() < GamePaks.LastUpdate(_paks!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ShowMods()
    {
        ModState[] order = [ModState.Outdated, ModState.Broken, ModState.TooOld, ModState.OldShaders, ModState.Optional, ModState.Fixed, ModState.Unreadable, ModState.Fine];
        var rows = _reports.Where(r => r.State != ModState.Fine || r.Notes.Count > 0)
            .OrderBy(r => Array.IndexOf(order, r.State)).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => new ModRow(r)).ToList();
        ModList.ItemsSource = rows;
        foreach (var row in rows) row.PropertyChanged += (_, _) => ShowSelectAll();
        ShowSelectAll();
        var fixes = _scanned ? ModRepairer.FindFixes(_mods!).Count : 0;
        _sure = false;
        UndoAllButton.Content = $"undo all ({fixes})";
        UndoAllButton.IsVisible = fixes > 0;
        EmptyText.IsVisible = Frame.Talking = rows.Count == 0;
        EmptyText.Text = !_scanned ? "" : _reports.Count == 0 ? "There are no mods in this folder." : "Nothing to fix here.";
        (TitleArt.Drawing, var title) = !_scanned ? ("title-unscanned", "Mods No Worky?")
            : _reports.Any(IsBad) ? ("title-broken", "Mods No Worky!")
            : ("title-fixed", "Mods Worky!");
        AutomationProperties.SetName(TitleArt, title);
    }

    /// <summary>The mascot greets, mocks whoever still hasn't scanned, and finally does it for them.</summary>
    /// <param name="updated">Starts with the news that the fixes may be outdated, and skips the greeting.</param>
    private async void Chat(bool updated)
    {
        _chat.Cancel();
        var stop = (_chat = new CancellationTokenSource()).Token;
        try
        {
            if (updated) _line = Nagging - 1;
            else if (_line >= Lines.Length) _line = Nagging;
            for (; _line < Lines.Length; _line++, updated = false)
            {
                var nagging = _line >= Nagging || updated;
                var (pose, text) = updated ? ("point", "The game updated! Some of my fixes may be broken again. Press SCAN and I'll check them.")
                    : Lines[_line];
                Mascot.Drawing = pose;
                var skip = (_skip = new TaskCompletionSource()).Task;
                // Letter by letter, unless movement is switched off.
                for (var shown = Doodle.Wobble ? 1 : text.Length; shown <= text.Length && !skip.IsCompleted; shown++)
                {
                    EmptyText.Text = text[..shown];
                    await Task.Delay(text[shown - 1] == '-' ? 250 : 30, stop); // s-p-e-l-l-e-d words go slowly
                }
                await Task.WhenAny(Task.Delay(nagging && _line < Lines.Length - 1 ? 4000 : 2500, stop), skip);
                stop.ThrowIfCancellationRequested(); // WhenAny doesn't
            }

            Mascot.Drawing = "press";
            await Task.Delay(700, stop);
            Mascot.RenderTransform = TransformOperations.Parse("translateY(36px)");
            await Task.Delay(200, stop);
            ((IPseudoClasses) ScanButton.Classes).Set(":pressed", true);
            await Task.Delay(350, stop);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            ((IPseudoClasses) ScanButton.Classes).Set(":pressed", false);
            Mascot.RenderTransform = TransformOperations.Parse("translateY(0px)");
        }
        await ScanMods();
    }

    /// <summary>A click on the speech bubble goes on to the next line.</summary>
    private void OnSkip(object? sender, PointerPressedEventArgs e) => _skip.TrySetResult();

    private void Say(string mood, string text)
    {
        Mascot.Drawing = mood;
        StatusText.Text = text;
    }
}
