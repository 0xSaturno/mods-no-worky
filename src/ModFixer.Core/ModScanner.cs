using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UAssetTool.IoStore;
using FPackageId = UAssetTool.ZenPackage.FPackageId;

namespace ModFixer.Core;

/// <summary>One edit: in <paramref name="Package"/>, use texture <paramref name="To"/> instead of <paramref name="From"/>.</summary>
/// <param name="InMod">True when the package is the mod's own; false when it is the game's current material.</param>
/// <param name="Id">The package's id in its container. The name written inside a mod's package can be wrong, so never look one up by name.</param>
/// <param name="IsDetail">Hardly anybody would notice that the texture is gone.</param>
public sealed record Repoint(ulong Id, string Package, string From, string To, bool InMod, bool IsDetail);

/// <summary>A file of the mod's own that the current game misreads, and can crash on: see <see cref="LayoutPatcher"/>.</summary>
public sealed record OldFile(ulong Id, string Package);

/// <summary>
/// Optional: it looks about right as it is. Either all it lost is surface detail (<see cref="Repoint.IsDetail"/>),
/// or some of its textures were never there and the game probably has the ones it means.
/// Outdated: it has a fix, but the game or the mods changed since. Fixing rebuilds it, or removes it when there is nothing left to fix.
/// TooOld: it has files from an older game that can crash the current one or not work in it, and a fix can't update them.
/// OldShaders: its own materials were compiled for an older game, which nothing but a new version of the mod solves.
/// </summary>
public enum ModState { Fine, Broken, Outdated, TooOld, OldShaders, Optional, Fixed, Unreadable }

/// <param name="Repoints">Everything the mod needs, already fixed or not: a fix is always written whole.</param>
/// <param name="OldFiles">The same for its files from an older game.</param>
/// <param name="Guesses">Edits only made when the user asks.</param>
/// <param name="FixUtoc">Where its fix is, or would go.</param>
public sealed record ModReport(string UtocPath, string FixUtoc, ModState State, IReadOnlyList<Repoint> Repoints, IReadOnlyList<OldFile> OldFiles, IReadOnlyList<Repoint> Guesses, IReadOnlyList<string> Notes)
{
    public string Name => Path.GetFileNameWithoutExtension(UtocPath);
}

/// <summary>
/// Finds mods hurt by the game moving textures: a mod's texture no material uses any more, or a mod's own material
/// that still asks for a texture the game deleted. Also finds files the current game misreads. Nothing is written.
/// </summary>
public static partial class ModScanner
{
    /// <summary>Materials are a few hundred KB at most, and bigger packages (textures, meshes, animations) import no textures.</summary>
    private const ulong MaxMaterialSize = 4 << 20;

    /// <param name="Files">Those with contents that depend on the game's version.</param>
    /// <param name="Behind">What the game's own blueprints have that its versions of them lack.</param>
    /// <param name="Reshaped">The skins (1050310) whose model it replaces.</param>
    private sealed record Container(string Utoc, HashSet<ulong> Packages, Dictionary<ulong, Material> Materials, Dictionary<ulong, Contents> Files, Dictionary<ulong, string> Behind, HashSet<string> Reshaped, string? Error);
    /// <param name="Exports">As in <see cref="Material"/>, after bringing it up to date.</param>
    /// <param name="IsOld">Made for an older game.</param>
    /// <param name="CanUpdate">A fix may bring it up to date.</param>
    private sealed record Contents(string Package, string Exports, bool IsOld, bool CanUpdate);
    /// <param name="Exports">Hash of everything after the header, which a fix only brings up to date: it tells which material a fix was made from.</param>
    /// <param name="Shaders">The compiled shaders it asks the game for; null when it uses its parent's.</param>
    private sealed record Material(string Package, IReadOnlyList<string> Imports, HashSet<ulong> ImportIds, string Exports, string? Shaders);

    public static IReadOnlyList<ModReport> Scan(string modsFolder, GamePaks game, TextureTable table, IProgress<string>? progress = null)
    {
        // A container without its .pak is switched off (mod managers rename the .pak), so the game never loads it.
        var containers = Directory.GetFiles(modsFolder, "*.utoc", SearchOption.AllDirectories)
            .Where(f => File.Exists(Path.ChangeExtension(f, ".pak")))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                progress?.Report(Path.GetFileNameWithoutExtension(f));
                return Open(f, game);
            }).ToList();

        var mods = containers.Where(c => !ModRepairer.IsFix(c.Utoc)).ToList();
        var fixes = containers.Except(mods).ToDictionary(c => c.Utoc, StringComparer.OrdinalIgnoreCase);
        var installed = mods.SelectMany(c => c.Packages).ToHashSet();
        var materials = mods.SelectMany(c => c.Materials).ToLookup(m => m.Key, m => m.Value);
        var reshaped = mods.SelectMany(c => c.Reshaped).ToHashSet();

        // What every mod needs, as if no fix existed. Two mods can need edits in one game material, so each fix must hold both.
        var gameMaterials = new Dictionary<ulong, Material?>();
        var needs = mods.ToDictionary(m => m, TryNeeds);
        var gameEdits = needs.Values.SelectMany(n => n.Repoints).Where(r => !r.InMod).ToLookup(r => r.Id);
        // A fix keeps working on the game's materials after its mod is gone, and then asks for textures nobody has.
        var fixPaths = ModRepairer.FixPaths(mods.Select(m => m.Utoc));
        var orphans = fixes.Keys.Except(fixPaths.Values, StringComparer.OrdinalIgnoreCase)
            .Select(f => new ModReport(ModRepairer.ModPath(f), f, ModState.Outdated, [], [], [], ["Its mod is gone or switched off."]));
        return [.. mods.Select(Report), .. orphans];

        ModReport Report(Container mod)
        {
            var (repoints, oldFiles, guesses, notes, solvedByOthers, error) = needs[mod];
            var fixPath = fixPaths[mod.Utoc];
            if (error is not null) return new ModReport(mod.Utoc, fixPath, ModState.Unreadable, [], [], [], [error]);
            var fix = fixes.GetValueOrDefault(fixPath);
            var problem = fix is null ? null : ProblemWith(fix, mod, repoints, oldFiles);
            if (problem is not null) (repoints, notes) = ([.. repoints, .. guesses.Where(g => Holds(fix!, g))], [problem, .. notes]);

            var oldShaders = mod.Materials.Values.Where(m => m.Shaders is not null && !game.HasShaders(m.Shaders)).Select(m => Leaf(m.Package)).Distinct().ToList();
            if (oldShaders.Count > 0) notes = [$"Made for an older version of the game: {string.Join(", ", oldShaders)}", .. notes];

            var tooOld = mod.Files.Where(f => f.Value is { IsOld: true, CanUpdate: false } && !BelongsToAnother(mod, f.Key)).Select(f => Leaf(f.Value.Package)).Distinct().ToList();
            if (tooOld.Count > 0) notes = [$"Made for an older version of the game, so these may crash it or not work. Only the mod's maker can make them again: {string.Join(", ", tooOld)}", .. notes];

            var state = problem is not null ? ModState.Outdated
                : fix is null && (oldFiles.Count > 0 || repoints.Any(r => !r.IsDetail)) ? ModState.Broken
                : tooOld.Count > 0 ? ModState.TooOld
                : oldShaders.Count > 0 ? ModState.OldShaders
                : fix is null && repoints.Count > 0 || guesses.Any(g => fix is null || !Holds(fix, g)) ? ModState.Optional
                : fix is not null || solvedByOthers ? ModState.Fixed
                : ModState.Fine;
            return new ModReport(mod.Utoc, fixPath, state, repoints, oldFiles, state == ModState.Fixed ? [] : guesses, notes);
        }

        (List<Repoint> Repoints, List<OldFile> OldFiles, List<Repoint> Guesses, List<string> Notes, bool SolvedByOthers, string? Error) TryNeeds(Container mod)
        {
            try
            {
                return mod.Error is null ? Needs(mod) : ([], [], [], [], false, mod.Error);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) // a file cut off in a texture only shows here
            {
                return ([], [], [], [], false, $"Couldn't read it: {ex.Message}");
            }
        }

        (List<Repoint> Repoints, List<OldFile> OldFiles, List<Repoint> Guesses, List<string> Notes, bool SolvedByOthers, string? Error) Needs(Container mod)
        {
            var repoints = new List<Repoint>();
            var guesses = new List<Repoint>();
            var notes = new List<string>();
            var solvedByOthers = false;

            // The mod replaces a texture its material no longer uses. A material that this or another mod ships is that mod's own business:
            // a fix loads above every mod, and skins share textures, so it would undo a mod made for another skin.
            foreach (var use in mod.Packages.SelectMany(table.UsesOf).Where(u => ModRepairer.IsAllowed(u.Material)).OrderBy(u => u.Material, StringComparer.OrdinalIgnoreCase))
            {
                var material = FPackageId.FromName(use.Material);
                if (mod.Packages.Contains(material) || mod.Packages.Contains(FPackageId.FromName(use.New))) continue;
                if (materials[material].Any(m => m.ImportIds.Contains(FPackageId.FromName(use.Old)))) solvedByOthers = true;
                else if (installed.Contains(material)) continue;
                else if (GameMaterial(material) is not { } current) notes.Add($"{Leaf(use.Material)} is no longer in the game.");
                else if (current.ImportIds.Contains(FPackageId.FromName(use.Old))) continue; // the table is from another game update, and this one uses the mod's texture
                else if (!current.ImportIds.Contains(FPackageId.FromName(use.New))) notes.Add($"{Leaf(use.Material)}: the game changed its textures again, so I need an update to fix it.");
                else if (use.Ambiguous) notes.Add($"{Leaf(use.Material)}: two of its textures were merged into {Leaf(use.New)}, so it needs fixing by hand.");
                else repoints.Add(new Repoint(material, use.Material, use.Old, use.New, InMod: false, IsDetail: false));
            }
            repoints = WhatShows(mod, repoints);

            // The mod's own material uses a texture nothing provides.
            foreach (var (id, material) in mod.Materials.Where(m => ModRepairer.IsAllowed(m.Value.Package) && !BelongsToAnother(mod, m.Key)))
            foreach (var import in material.Imports.Where(Missing))
            {
                if (table.Moved(FPackageId.FromName(import)) is { } moved && game.Has(FPackageId.FromName(moved.New)))
                    repoints.Add(new Repoint(id, material.Package, import, moved.New, InMod: true, IsDetail: NormalMap().IsMatch(import)));
                else if (OriginalOf(import) is { } original)
                    guesses.Add(new Repoint(id, material.Package, import, original, InMod: true, IsDetail: false));
                else notes.Add($"{Leaf(material.Package)} needs {Leaf(import)}, which isn't in the game or your mods.");
            }
            notes.AddRange(mod.Behind.Where(b => !BelongsToAnother(mod, b.Key)).Select(b => b.Value));
            var oldFiles = mod.Files.Where(f => f.Value is { IsOld: true, CanUpdate: true } && !BelongsToAnother(mod, f.Key)).Select(f => new OldFile(f.Key, f.Value.Package)).ToList();
            return (repoints, oldFiles, guesses, [.. notes.Distinct()], solvedByOthers, null);
        }

        // Many mods ship textures they never changed, or changed too little to see: then the game's own does just as well.
        List<Repoint> WhatShows(Container mod, List<Repoint> lost)
        {
            if (lost.Count == 0) return lost;
            using var reader = new IoStoreReader(mod.Utoc, GamePaks.AesKey);
            var subtle = false;
            // Colors first: they are the likeliest to show, and one that does settles it.
            foreach (var texture in lost.GroupBy(r => (r.From, r.To)).OrderByDescending(t => t.Key.From.EndsWith("_D", StringComparison.OrdinalIgnoreCase)))
            {
                // Bumps and shading made for the game's own shape are much like the game's. An add-on can be made for another mod's shape.
                if (SurfaceMap().IsMatch(texture.Key.From) && mod.Reshaped.Count == 0 && !reshaped.Contains(SkinOf(texture.Key.From))) subtle = true;
                else if (Difference(reader, texture.Key.From, texture.Key.To) is not { } difference || difference > TexturePreview.Subtle) return lost;
                else subtle |= difference > TexturePreview.Same;
            }
            return subtle ? [.. lost.Select(r => r with { IsDetail = true })] : [];
        }

        // Null when they can't be compared.
        int? Difference(IoStoreReader reader, string own, string current)
        {
            var (from, to) = (FPackageId.FromName(own), FPackageId.FromName(current));
            byte[]? Chunk(EIoChunkType type) => reader.Toc.Chunks.Where(c => c.Id == from && c.GetChunkType() == type).Select(reader.ReadChunk).FirstOrDefault();
            return Chunk(EIoChunkType.ExportBundleData) is { } mine && TexturePreview.Read(mine, () => Chunk(EIoChunkType.BulkData)) is { } a
                && game.Read(to) is { } theirs && TexturePreview.Read(theirs, () => game.ReadBulk(to)) is { } b ? a.DifferenceFrom(b) : null;
        }

        // The game uses another mod's version of this package, not this mod's or its own.
        bool BelongsToAnother(Container mod, ulong package) => mod.Packages.Contains(package)
            ? mods.Any(m => m != mod && m.Packages.Contains(package) && LoadsAbove(m.Utoc, mod.Utoc))
            : installed.Contains(package);

        // Null when the fix still does its whole job.
        string? ProblemWith(Container fix, Container mod, List<Repoint> repoints, List<OldFile> oldFiles)
        {
            if (fix.Materials.Values.Select(m => m.Package).Concat(fix.Files.Values.Select(f => f.Package)).Any(p => !ModRepairer.IsAllowed(p))) return "Its fix changes map files, which the game doesn't allow.";
            foreach (var (id, repaired) in fix.Materials)
            {
                var source = mod.Materials.GetValueOrDefault(id) ?? GameMaterial(id);
                if (source?.Exports != repaired.Exports) return "The game or the mod was updated after this fix was made.";
                if (BelongsToAnother(mod, id)) return "It overrides another of your mods.";
                if (repaired.Imports.Any(i => Missing(i) && !source.ImportIds.Contains(FPackageId.FromName(i)))
                    || !mod.Materials.ContainsKey(id) && gameEdits[id].Any(e => !Holds(fix, e)))
                    return "Your other mods changed since this fix was made.";
            }
            foreach (var (id, repaired) in fix.Files.Where(f => !fix.Materials.ContainsKey(f.Key)))
            {
                if (mod.Files.GetValueOrDefault(id)?.Exports != repaired.Exports) return "The game or the mod was updated after this fix was made.";
                if (BelongsToAnother(mod, id)) return "It overrides another of your mods.";
            }
            if (oldFiles.Any(f => !fix.Packages.Contains(f.Id))) return "The game or the mod was updated after this fix was made.";
            return repoints.All(r => Holds(fix, r)) ? null : "Your other mods changed since this fix was made.";
        }

        static bool Holds(Container fix, Repoint edit) =>
            fix.Materials.GetValueOrDefault(edit.Id) is { } m && m.ImportIds.Contains(FPackageId.FromName(edit.InMod ? edit.To : edit.From));

        bool Missing(string import) =>
            !import.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase) && FPackageId.FromName(import) is var id && !game.Has(id) && !installed.Contains(id);

        // A mod maker moved a game texture to the mod's own folder and forgot to pack it. Its name still says which skin it came
        // from (T_1048302_Equip_03_D), and the game keeps a skin's textures in one of a few folders. Null unless exactly one fits.
        string? OriginalOf(string import)
        {
            var name = SkinTexture().Match(Leaf(import));
            if (!name.Success) return null;
            var (skin, form) = (name.Groups["skin"].Value, name.Groups["form"].Value);
            var found = new[] { "Texture", "Textures", "Texturex" }
                .SelectMany(f => new[] { f, f + "/Hair", $"{f}/{form}" }.Where(f => !f.EndsWith('/')))
                .Select(f => $"/Game/Marvel/Characters/{skin[..4]}/{skin}/{f}/{Leaf(import)}")
                .Select(p => game.Has(FPackageId.FromName(p)) ? p : table.Moved(FPackageId.FromName(p))?.New)
                .Where(p => p is not null && game.Has(FPackageId.FromName(p))).Distinct().ToList();
            return found.Count == 1 ? found[0] : null;
        }

        Material? GameMaterial(ulong id)
        {
            if (!gameMaterials.TryGetValue(id, out var material))
                gameMaterials[id] = material = game.Read(id) is { } data ? ReadMaterial("", data, ZenPatcher.ReadHeader(data)) : null;
            return material;
        }
    }

    /// <summary>The game's own rule: the highest _N_P number wins (eight nines is its cap), then the first lowercase path.</summary>
    private static bool LoadsAbove(string utoc, string other)
    {
        var (a, b) = (Number(utoc), Number(other));
        return a != b ? a > b : string.CompareOrdinal(PathOf(utoc), PathOf(other)) < 0;

        static long Number(string file) => long.TryParse(PatchNumber().Match(file).Groups[1].Value, out var number) ? Math.Min(number, 99_999_999) : 0;
        static string PathOf(string file) => file.Replace('\\', '/').ToLowerInvariant();
    }

    private static Container Open(string utoc, GamePaks game)
    {
        var packages = new HashSet<ulong>();
        var materials = new Dictionary<ulong, Material>();
        var files = new Dictionary<ulong, Contents>();
        var behind = new Dictionary<ulong, string>();
        var reshaped = new HashSet<string>();
        try
        {
            using var reader = new IoStoreReader(utoc, GamePaks.AesKey);
            for (var i = 0; i < reader.Toc.Chunks.Count; i++)
            {
                var chunk = reader.Toc.Chunks[i];
                if (chunk.GetChunkType() != EIoChunkType.ExportBundleData) continue;
                packages.Add(chunk.Id);
                var file = reader.GetChunkPath(chunk);
                if (file is not null && SkinModel().IsMatch(file)) reshaped.Add(SkinOf(file));

                // Of a big package only the header, until that says the rest matters.
                var isBig = reader.Toc.ChunkOffsetLengths[i].Length > MaxMaterialSize;
                var data = isBig ? reader.ReadChunkPrefix(chunk, ZenPatcher.HeaderSize(reader.ReadChunkPrefix(chunk, 8))) : reader.ReadChunk(chunk);
                var header = ZenPatcher.ReadHeader(data);
                var package = PackageOf(file) ?? header.PackageName();
                if (LayoutPatcher.Concerns(header, PropertyLayouts.BuiltIn))
                {
                    if (isBig) data = reader.ReadChunk(chunk);
                    byte[]? updated = null;
                    var isOld = false;
                    try
                    {
                        updated = LayoutPatcher.Update(data, header, PropertyLayouts.BuiltIn, () => game.Read(chunk.Id), id => ModRepairer.ReadFor(reader, game, id));
                        isOld = updated is not null;
                    }
                    catch (NotSupportedException)
                    {
                        isOld = true;
                    }
                    catch (InvalidDataException) { } // some classes can't be read in any version, so that says nothing about the mod
                    data = updated ?? data;
                    files[chunk.Id] = new Contents(package, HashOfExports(data, header), isOld, updated is not null && ModRepairer.IsAllowed(package));
                }
                // One made in the editor, with its properties' names, is no copy of the game's and has parts of its own.
                if (LayoutPatcher.IsUnversioned(header) && header.ExportMap.Any(e => BlueprintClasses.Contains(e.ClassIndex.Value)) && game.Read(chunk.Id) is { } own && Lacks(header, ZenPatcher.ReadHeader(own)) is { Count: > 0 } lacks)
                    behind[chunk.Id] = $"The game's {Leaf(package)} has {lacks.Count} parts this mod's doesn't: {string.Join(", ", lacks.Take(5))}{(lacks.Count > 5 ? " and more" : "")}. If the mod's maker didn't remove them, they are new, and only the maker can add them.";
                if (!isBig && header.ExportMap.Any(e => MaterialClasses.Contains(e.ClassIndex.Value))) materials[chunk.Id] = ReadMaterial(package, data, header);
            }
            return new Container(utoc, packages, materials, files, behind, reshaped, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Mods are packed by many tools; one odd container must not stop the scan.
            return new Container(utoc, packages, [], [], [], [], $"Couldn't read it: {ex.Message}");
        }
    }

    private static Material ReadMaterial(string package, byte[] data, UAssetTool.ZenPackage.FZenPackageHeader header)
    {
        var imports = ZenPatcher.ImportedNames(header);
        return new Material(package, imports, [.. imports.Select(FPackageId.FromName)], HashOfExports(data, header), ShadersOf(data));
    }

    private static string HashOfExports(byte[] data, UAssetTool.ZenPackage.FZenPackageHeader header) => Convert.ToHexString(SHA1.HashData(data.AsSpan((int) header.Summary.HeaderSize)));

    /// <summary>
    /// A material with shaders of its own ends with <c>int32 1 (shared code), FName platform, FSHAHash</c>: the hash the game looks up in
    /// its shader library. The platform is an entry of the shaders' own name table, so a small index and number 0.
    /// </summary>
    private static string? ShadersOf(ReadOnlySpan<byte> data)
    {
        if (data.Length > 4 && BitConverter.ToUInt32(data[^4..]) == 0x9E2A83C1) data = data[..^4]; // the mark every package file ends with
        // Some packers leave an empty int32 behind the shaders.
        return At(data) ?? (data.Length > 4 && BitConverter.ToInt32(data[^4..]) == 0 ? At(data[..^4]) : null);

        static string? At(ReadOnlySpan<byte> data)
        {
            if (data.Length < 32) return null;
            var end = data[^32..];
            return BitConverter.ToInt32(end) == 1 && BitConverter.ToInt32(end[4..]) is > 0 and < 10_000 && BitConverter.ToInt32(end[8..]) == 0
                && end[12..].Count((byte) 0) < 5 ? Convert.ToHexString(end[12..]) : null;
        }
    }

    /// <summary>The objects only the game's version of a blueprint has.</summary>
    private static List<string> Lacks(UAssetTool.ZenPackage.FZenPackageHeader mod, UAssetTool.ZenPackage.FZenPackageHeader game)
    {
        static IEnumerable<string> Names(UAssetTool.ZenPackage.FZenPackageHeader header) => header.ExportMap.Select(e => header.GetName(e.ObjectName));
        return [.. Names(game).Except(Names(mod), StringComparer.OrdinalIgnoreCase)];
    }

    private static readonly HashSet<ulong> MaterialClasses = Classes("Engine.MaterialInstanceConstant", "Engine.Material");
    private static readonly HashSet<ulong> BlueprintClasses = Classes("Engine.BlueprintGeneratedClass", "Engine.AnimBlueprintGeneratedClass", "UMG.WidgetBlueprintGeneratedClass");

    private static HashSet<ulong> Classes(params string[] names) => [.. names.Select(n => UAssetTool.ZenPackage.FPackageObjectIndex.CreateScriptImport("/Script/" + n).Value)];

    /// <summary><c>../../../Marvel/Content/X/Y.uasset</c> → <c>/Game/X/Y</c>; null for a path outside the game's content.</summary>
    private static string? PackageOf(string? file)
    {
        const string content = "Marvel/Content/";
        var start = file?.IndexOf(content, StringComparison.OrdinalIgnoreCase) ?? -1;
        return start < 0 ? null : "/Game/" + Path.ChangeExtension(file![(start + content.Length)..], null);
    }

    [GeneratedRegex(@"^T_(?<skin>1\d{6})_((?<form>1\d{4})_)?", RegexOptions.IgnoreCase)]
    private static partial Regex SkinTexture();

    [GeneratedRegex(@"_(\d+)_P\.utoc$", RegexOptions.IgnoreCase)]
    private static partial Regex PatchNumber();

    [GeneratedRegex(@"_N(_\d+)*$", RegexOptions.IgnoreCase)]
    private static partial Regex NormalMap();

    [GeneratedRegex(@"_(N|AO)(_\d+)*$", RegexOptions.IgnoreCase)]
    private static partial Regex SurfaceMap();

    /// <summary>A skin's model, not the skeleton, physics or animation beside it.</summary>
    [GeneratedRegex(@"/SK_[^/]*(?<!_PhysicsAsset|_Skeleton|_AnimBlueprint)\.uasset$", RegexOptions.IgnoreCase)]
    private static partial Regex SkinModel();

    [GeneratedRegex(@"/Characters/\d{4}/(\d{7})/", RegexOptions.IgnoreCase)]
    private static partial Regex SkinFolder();

    private static string SkinOf(string path) => SkinFolder().Match(path).Groups[1].Value;

    internal static string Leaf(string package) => package[(package.LastIndexOf('/') + 1)..];
}
