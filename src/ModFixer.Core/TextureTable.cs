using System.IO.Compression;
using UAssetTool.ZenPackage;

namespace ModFixer.Core;

/// <summary>A texture the game dropped (or stopped using) and the one its material uses now.</summary>
public sealed record MovedTexture(string Old, string New);

/// <param name="Ambiguous">Other parameters of this material now share <paramref name="New"/>, so one import can't be repointed alone.</param>
public sealed record TextureUse(string Material, string Old, string New, bool Ambiguous);

/// <summary>
/// Which texture each game material used before the textures were merged, and which it uses now.
/// Built once per game update from both builds (`modfixer-cli build-table`) and shipped inside the app.
/// </summary>
public sealed class TextureTable
{
    private readonly Dictionary<ulong, MovedTexture?> _moved = [];
    private readonly Dictionary<ulong, List<TextureUse>> _uses = [];

    public int Textures => _moved.Count;
    public IEnumerable<TextureUse> Uses => _uses.Values.SelectMany(u => u);

    public MovedTexture? Moved(ulong oldTexture) => _moved.GetValueOrDefault(oldTexture);
    public IReadOnlyList<TextureUse> UsesOf(ulong oldTexture) => _uses.GetValueOrDefault(oldTexture) ?? [];

    public static TextureTable LoadBuiltIn()
    {
        using var stream = typeof(TextureTable).Assembly.GetManifestResourceStream("moved-textures.tsv.gz")
                           ?? throw new InvalidOperationException("This build has no texture table.");
        return Load(stream);
    }

    public static TextureTable Load(Stream gzip)
    {
        var table = new TextureTable();
        using var reader = new StreamReader(new GZipStream(gzip, CompressionMode.Decompress));
        while (reader.ReadLine() is { } line)
        {
            var c = line.Split('\t');
            var use = new TextureUse(c[0], c[1], c[2], c[3] == "1");
            var id = FPackageId.FromName(use.Old);
            if (!table._uses.TryGetValue(id, out var uses)) table._uses[id] = uses = [];
            uses.Add(use);
            // Null when materials went different ways: then only the material itself says what replaced it.
            if (!table._moved.TryAdd(id, new MovedTexture(use.Old, use.New)) && table._moved[id] is { } known && !known.New.Equals(use.New, StringComparison.OrdinalIgnoreCase))
                table._moved[id] = null;
        }
        return table;
    }

    /// <param name="oldTsv">`pakcli mitex Marvel/Content/Marvel/` run on the old build.</param>
    /// <param name="newTsv">The same on the current build.</param>
    public static int Build(string oldTsv, string newTsv, string output)
    {
        var old = ReadDump(oldTsv);
        var rows = new List<TextureUse>();
        foreach (var material in ReadDump(newTsv).GroupBy(p => p.Key.Material, StringComparer.OrdinalIgnoreCase))
        foreach (var current in material.GroupBy(p => p.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (current.Key == "None" || current.Key[0] == '#') continue;
            var before = current.Select(p => old.GetValueOrDefault(p.Key)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var texture in before)
                if (texture is not null && texture != "None" && texture[0] != '#' && !texture.Equals(current.Key, StringComparison.OrdinalIgnoreCase))
                    rows.Add(new TextureUse(PackageName(material.Key), PackageName(texture), PackageName(current.Key), before.Count > 1));
        }

        using var writer = new StreamWriter(new GZipStream(File.Create(output), CompressionLevel.SmallestSize)) { NewLine = "\n" };
        foreach (var r in rows.OrderBy(r => r.Material, StringComparer.Ordinal).ThenBy(r => r.Old, StringComparer.Ordinal))
            writer.WriteLine($"{r.Material}\t{r.Old}\t{r.New}\t{(r.Ambiguous ? 1 : 0)}");
        return rows.Count;
    }

    private static Dictionary<(string Material, string Parameter), string> ReadDump(string tsv)
    {
        var rows = new Dictionary<(string, string), string>();
        foreach (var line in File.ReadLines(tsv))
        {
            var c = line.Split('\t');
            rows[(c[0], c[1])] = c[2];
        }
        return rows;
    }

    /// <summary><c>Marvel/Content/X/Y.uasset</c> → <c>/Game/X/Y</c>.</summary>
    private static string PackageName(string file)
    {
        var path = Path.ChangeExtension(file, null);
        if (path.StartsWith("Marvel/Content/", StringComparison.OrdinalIgnoreCase)) return "/Game/" + path["Marvel/Content/".Length..];
        // Engine/Content/X → /Engine/X, Marvel/Plugins/Name/Content/X → /Name/X
        var content = path.IndexOf("/Content/", StringComparison.OrdinalIgnoreCase);
        var root = path[..content];
        return $"/{root[(root.LastIndexOf('/') + 1)..]}/{path[(content + "/Content/".Length)..]}";
    }
}
