using System.Text.RegularExpressions;
using UAssetTool.IoStore;

namespace ModFixer.Core;

/// <param name="FixUtoc">Null when nothing could be fixed.</param>
public sealed record RepairResult(string? FixUtoc, int Files, IReadOnlyList<string> Problems);

/// <summary>Writes a small add-on mod beside a broken one, holding only the edited files. The mod itself is never touched.</summary>
public static partial class ModRepairer
{
    /// <summary>
    /// The game ranks mods by the _N_P number (eight nines is its cap), then by name. '!' sorts before '_', so the fix
    /// also beats a mod that already uses eight nines.
    /// </summary>
    private const string Suffix = "!ModFixer", Priority = "_99999999_P";

    private const string MountPoint = "../../../";
    private static readonly string[] Extensions = [".utoc", ".ucas", ".pak"]; // the .pak makes the game load the others, so it comes last

    /// <summary>
    /// Folders no mod may touch: the game treats changes to maps and cameras as cheating. Same rules as Project Galacta's mod loader.
    /// Some emote props under /Environment use copies of skin materials, so those simply keep the game's look.
    /// </summary>
    public static bool IsAllowed(string package)
    {
        bool Has(string text) => package.Contains(text, StringComparison.OrdinalIgnoreCase);
        return !Has("/Environment") && !Has("CameraShake") && !(Has("Ability") && Has("Camera"));
    }

    public static bool IsFix(string utoc) => FixName().IsMatch(utoc);

    /// <summary>Every fix in a folder, also those whose mod is gone.</summary>
    public static IReadOnlyList<string> FindFixes(string modsFolder) => [.. Directory.GetFiles(modsFolder, "*.utoc", SearchOption.AllDirectories).Where(IsFix)];

    /// <summary>Where each mod's fix goes: X_9999999_P → X!ModFixer_99999999_P. Mods that differ only in their number get !ModFixer2, 3, …</summary>
    internal static Dictionary<string, string> FixPaths(IEnumerable<string> mods) => mods
        .GroupBy(m => PatchSuffix().Replace(m, ""), StringComparer.OrdinalIgnoreCase)
        .SelectMany(same => same.OrderBy(m => m.Length).ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
            .Select((mod, i) => (mod, fix: same.Key + Suffix + (i == 0 ? "" : i + 1) + Priority + ".utoc")))
        .ToDictionary(m => m.mod, m => m.fix);

    /// <summary>A name for the mod a fix belonged to, when that mod is gone.</summary>
    internal static string ModPath(string fixUtoc) => FixName().Replace(fixUtoc, "_9999999_P.utoc");

    /// <param name="mod">Its guesses are only applied when nothing else is really wrong with it (<see cref="ModState.Optional"/>).</param>
    /// <param name="all">The whole scan: when two mods need the same game material, both fixes get both edits, so either may win.</param>
    public static RepairResult Repair(ModReport mod, IReadOnlyList<ModReport> all, GamePaks game)
    {
        if (mod.State == ModState.Outdated && mod.Repoints.Count + mod.OldFiles.Count == 0)
        {
            Remove(mod.FixUtoc);
            return new RepairResult(null, 0, []);
        }

        var problems = new List<string>();
        var packages = new List<(ulong Id, string Package, byte[] Data, IReadOnlyList<Repoint> Edits)>();
        using (var reader = new IoStoreReader(mod.UtocPath, GamePaks.AesKey))
        {
            var old = mod.OldFiles.Select(f => f.Id).ToHashSet();
            var wanted = mod.Repoints.Concat(mod.State == ModState.Optional ? mod.Guesses : []).ToLookup(r => r.Id);
            foreach (var (id, name, inMod) in wanted.SelectMany(g => g).Select(r => (r.Id, r.Package, r.InMod)).Concat(mod.OldFiles.Select(f => (f.Id, f.Package, true))).DistinctBy(f => f.Id))
            {
                var edits = (inMod ? wanted[id] : wanted[id].Concat(all.SelectMany(m => m.Repoints).Where(r => !r.InMod && r.Id == id)))
                    .DistinctBy(r => r.From.ToLowerInvariant()).ToList();
                try
                {
                    var data = inMod
                        ? reader.ReadChunk(FIoChunkId.FromPackageId(new FPackageId(id), 0, EIoChunkType.ExportBundleData))
                        : game.Read(id) ?? throw new InvalidDataException("it is no longer in the game");
                    if (old.Contains(id)) data = LayoutPatcher.Update(data, ZenPatcher.ReadHeader(data), PropertyLayouts.BuiltIn, () => game.Read(id), other => ReadFor(reader, game, other)) ?? data;
                    // A game material goes back to the mod's texture; a mod's material goes on to the game's new one.
                    packages.Add((id, name, ZenPatcher.Redirect(data, edits.Select(e => inMod ? (e.From, e.To) : (e.To, e.From))), edits));
                }
                catch (InvalidDataException ex)
                {
                    problems.Add($"{ModScanner.Leaf(name)} skipped: {ex.Message}.");
                }
            }
        }
        if (packages.Count == 0) return new RepairResult(null, 0, problems);

        var fix = mod.FixUtoc;
        var work = Directory.CreateTempSubdirectory("ModFixer_").FullName;
        try
        {
            var built = Path.Combine(work, Path.GetFileName(fix));
            Write(built, packages.Select(p => (p.Id, p.Package, p.Data)));
            Verify(built, packages);
            Install(built, fix);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
        return new RepairResult(fix, packages.Count, problems);
    }

    /// <summary>A package as the mod sees it: its own, or else the game's.</summary>
    internal static byte[]? ReadFor(IoStoreReader mod, GamePaks game, ulong id) =>
        FIoChunkId.FromPackageId(new FPackageId(id), 0, EIoChunkType.ExportBundleData) is var chunk && mod.HasChunk(chunk) ? mod.ReadChunk(chunk) : game.Read(id);

    public static void Remove(string fixUtoc)
    {
        if (!IsFix(fixUtoc)) throw new ArgumentException("Only fixes made by this app can be removed.", nameof(fixUtoc));
        // The .utoc goes last: a running game locks the others, and a fix is only found by its .utoc.
        foreach (var extension in new[] { ".ucas", ".pak", ".utoc" }) File.Delete(Path.ChangeExtension(fixUtoc, extension));
    }

    private static void Write(string utoc, IEnumerable<(ulong Id, string Package, byte[] Data)> packages)
    {
        // Never encrypted: the game's mod check rejects an encrypted container with a readable index.
        using (var writer = new IoStoreWriter(utoc, EIoStoreTocVersion.PerfectHashWithOverflow, EIoContainerHeaderVersion.NoExportInfo, MountPoint))
        {
            foreach (var (id, package, data) in packages)
            {
                if (!IsAllowed(package)) throw new InvalidOperationException($"{package} must never be in a mod.");
                var header = ZenPatcher.ReadHeader(data);
                var entry = new StoreEntry { ExportCount = header.ExportMap.Count, ExportBundleCount = 1, LoadOrder = 0 };
                foreach (var import in header.ImportedPackages) entry.ImportedPackages.Add(new FPackageId(import));

                var file = "Marvel/Content/" + package["/Game/".Length..];
                writer.WritePackageChunk(FIoChunkId.FromPackageId(new FPackageId(id), 0, EIoChunkType.ExportBundleData), MountPoint + file + ".uasset", data, entry);
            }
            writer.Complete();
        }
        // An empty pak, like the game's own: after login the game unmounts mods whose .pak lists any file.
        CompanionPakWriter.Create(Path.ChangeExtension(utoc, ".pak"), MountPoint);
    }

    /// <summary>Reads the finished container back before it goes anywhere near the mods folder.</summary>
    private static void Verify(string utoc, List<(ulong Id, string Package, byte[] Data, IReadOnlyList<Repoint> Edits)> expected)
    {
        using var reader = new IoStoreReader(utoc, GamePaks.AesKey);
        foreach (var (id, package, data, edits) in expected)
        {
            var written = reader.ReadChunk(FIoChunkId.FromPackageId(new FPackageId(id), 0, EIoChunkType.ExportBundleData));
            var imports = ZenPatcher.ImportedNames(ZenPatcher.ReadHeader(written));
            if (!written.AsSpan().SequenceEqual(data) || edits.Any(e => !imports.Contains(e.InMod ? e.To : e.From, StringComparer.OrdinalIgnoreCase)))
                throw new IOException($"The fix did not read back correctly ({ModScanner.Leaf(package)}); nothing was installed.");
        }
    }

    private static void Install(string built, string fix)
    {
        File.Delete(Path.ChangeExtension(fix, ".pak")); // fails while the game runs, and then the old fix is still whole
        try
        {
            foreach (var extension in Extensions) File.Copy(Path.ChangeExtension(built, extension), Path.ChangeExtension(fix, extension), overwrite: true);
        }
        catch (Exception)
        {
            // Never leave the game half a mod. The fix can always be made again.
            foreach (var extension in Extensions)
                try { File.Delete(Path.ChangeExtension(fix, extension)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    [GeneratedRegex(@"!ModFixer[0-9]*_99999999_P\.utoc$", RegexOptions.IgnoreCase)]
    private static partial Regex FixName();

    [GeneratedRegex(@"(_\d+_P)?\.utoc$", RegexOptions.IgnoreCase)]
    private static partial Regex PatchSuffix();
}
