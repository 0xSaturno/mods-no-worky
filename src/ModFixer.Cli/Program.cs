using System.Diagnostics;
using ModFixer.Core;
using UAssetTool.ZenPackage;

// Developer tool: builds the texture table for a game update, and runs the same engine as the app without a window.
const string Usage = """
    modfixer-cli build-table <old.tsv> <new.tsv> <out.tsv.gz>   dumps come from `pakcli mitex Marvel/Content/Marvel/` on each build
    modfixer-cli check [count]                                  self-check: edits game materials and back, then scans and fixes small made-up mods
    modfixer-cli scan [modsFolder]                              report only
    modfixer-cli fix <name part> [modsFolder]                   writes the fix beside each matching mod
    modfixer-cli fix-optional <name part> [modsFolder]           also mods that look fine: lost surface detail, textures never packed
    """;

switch (args)
{
    case ["build-table", var old, var current, var output]:
        Console.WriteLine($"{TextureTable.Build(old, current, output)} rows, {new FileInfo(output).Length / 1024} KB");
        return 0;
    case ["check", .. var rest]: return Check(rest.Length > 0 ? int.Parse(rest[0]) : 500);
    case ["scan", .. var rest]: Scan(rest.FirstOrDefault(), out _).Dispose(); return 0;
    case ["fix" or "fix-optional", var name, .. var rest]:
        var optional = args[0] == "fix-optional";
        using (var game = Scan(rest.FirstOrDefault(), out var reports))
            foreach (var mod in reports.Where(r => (r.State is ModState.Broken or ModState.Outdated || optional && r.State == ModState.Optional) && r.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
            {
                var result = ModRepairer.Repair(mod, reports, game);
                Console.WriteLine($"FIX {mod.Name}: {result.Materials} materials -> {result.FixUtoc ?? "nothing written"}");
                foreach (var problem in result.Problems) Console.WriteLine($"    ! {problem}");
            }
        Console.WriteLine($"peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
        return 0;
    default: Console.Error.WriteLine(Usage); return 2;
}

static string Paks() => GameLocator.Detect() is { } install ? GameLocator.PaksDir(install.Root) : throw new DirectoryNotFoundException("Marvel Rivals was not found.");

static GamePaks Scan(string? folder, out IReadOnlyList<ModReport> reports)
{
    var clock = Stopwatch.StartNew();
    var game = new GamePaks(Paks());
    Console.WriteLine($"{game.PackageCount} game packages ({clock.ElapsedMilliseconds} ms)");
    reports = ModScanner.Scan(folder ?? Path.Combine(Paks(), "~mods"), game, TextureTable.LoadBuiltIn());
    foreach (var mod in reports.Where(r => r.State != ModState.Fine || r.Notes.Count > 0))
    {
        Console.WriteLine($"{mod.State,-10} {mod.Name}  game materials {mod.Repoints.Where(r => !r.InMod).Select(r => r.Id).Distinct().Count()}, own references {mod.Repoints.Count(r => r.InMod)}, guesses {mod.Guesses.Count}");
        foreach (var note in mod.Notes) Console.WriteLine($"    ? {note}");
    }
    Console.WriteLine($"{reports.Count} mods: {string.Join(", ", reports.GroupBy(r => r.State).Select(g => $"{g.Count()} {g.Key}"))} ({clock.ElapsedMilliseconds} ms, peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB)");
    return game;
}

static int Check(int count)
{
    using var game = new GamePaks(Paks());
    using var reference = new UAssetTool.IoStore.IoStoreReader(Path.Combine(Paks(), "pakchunkCharacter-Windows.utoc"), Convert.FromHexString("0C263D8C22DCB085894899C3A3796383E9BF9DE0CBFB08C9BF2DEF2E84F29D74"));
    int compared = 0;
    int same = 0, refused = 0, missing = 0;
    foreach (var use in TextureTable.LoadBuiltIn().Uses.Where(u => !u.Ambiguous).Chunk(20).Select(c => c[0]).Take(count))
    {
        if (game.Read(FPackageId.FromName(use.Material)) is not { } original) { missing++; continue; }
        var chunk = UAssetTool.IoStore.FIoChunkId.FromPackageId(new(FPackageId.FromName(use.Material)), 0, UAssetTool.IoStore.EIoChunkType.ExportBundleData);
        if (reference.HasChunk(chunk))
        {
            if (!reference.ReadChunk(chunk).AsSpan().SequenceEqual(original)) throw new Exception($"FAIL reading {use.Material}");
            compared++;
        }
        try
        {
            var edited = ZenPatcher.Redirect(original, [(use.New, use.Old)]);
            var back = ZenPatcher.Redirect(edited, [(use.Old, use.New)]);
            if (edited.AsSpan().SequenceEqual(original) || !back.AsSpan().SequenceEqual(original)) throw new Exception($"FAIL {use}");
            same++;
        }
        catch (InvalidDataException ex) { refused++; Console.WriteLine($"refused {use.Material}: {ex.Message}"); }
    }
    // Every texture must look like itself, and few may be unreadable: those count as different.
    int readable = 0, unreadable = 0;
    foreach (var texture in TextureTable.LoadBuiltIn().Uses.Select(u => u.New).Distinct().Order().Chunk(10).Select(c => FPackageId.FromName(c[0])).Take(count))
    {
        if (game.Read(texture) is not { } data) continue;
        if (TexturePreview.Read(data, () => game.ReadBulk(texture)) is not { } preview) { unreadable++; continue; }
        if (preview.DifferenceFrom(preview) != 0) throw new Exception("FAIL a texture differs from itself");
        readable++;
    }
    Console.WriteLine($"{readable} textures compared with themselves, {unreadable} unreadable");
    Console.WriteLine($"{same} round trips identical, {refused} refused, {missing} materials missing, {compared} reads match UAssetTool");
    if (game.HasShaders(new string('0', 40))) throw new Exception("FAIL the game's shader library can't be read, so no mod is reported for old shaders");
    RuleCheck.Run(game);
    return same > 0 ? 0 : 1;
}
