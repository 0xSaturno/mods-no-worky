using System.IO.Compression;
using UAssetAPI.Unversioned;
using UAssetTool.IoStore;
using UAssetTool.ZenPackage;

namespace ModFixer.Core;

/// <summary>
/// Which properties the game's classes had in each build. Cooked files store a property's place in its class instead of its name,
/// so a class that gains one makes every older file of it unreadable, and the game crashes on some of those.
/// Holds only classes that changed, and what they contain. Built from .usmap files (`modfixer-cli build-layouts`) and shipped inside the app.
/// </summary>
public sealed class PropertyLayouts
{
    /// <param name="Type">See <see cref="Encode"/>.</param>
    public sealed record Property(string Name, string Type);
    private sealed record Definition(int Build, string Super, Property[] Properties)
    {
        private string[]? _uses;
        /// <summary>The structs needed to read one: its parent, and those inside it.</summary>
        public string[] Uses => _uses ??= [.. Properties.SelectMany(p => StructsIn(p.Type)).Append(Super).Where(n => n != "").Distinct()];
    }

    private readonly Dictionary<string, List<Definition>> _structs = [];
    private readonly Dictionary<ulong, string> _classes = [], _structIds = [];
    private readonly Dictionary<(string, int), Property[]> _all = [];
    private readonly Dictionary<(string, int, int), int[]> _moves = [];
    private readonly Dictionary<(string, int, int), bool> _same = [];

    /// <summary>The build number of the newest game this knows, counted from 0.</summary>
    public int Current { get; private set; }

    /// <summary>Null for a class that never changed, and for blueprints.</summary>
    public string? ClassOf(FPackageObjectIndex index) => _classes.GetValueOrDefault(index.Value);

    /// <summary>Null for a struct no changed class holds.</summary>
    public string? StructOf(FPackageObjectIndex index) => _structIds.GetValueOrDefault(index.Value);

    /// <summary>A struct's properties in the order files count them: its own, then its parent's.</summary>
    public Property[] Of(string name, int build)
    {
        if (_all.TryGetValue((name, build), out var all)) return all;
        if (At(name, build) is not { } own) throw new InvalidDataException($"unknown type {name}");
        return _all[(name, build)] = own.Super == "" ? own.Properties : [.. own.Properties, .. Of(own.Super, build)];
    }

    private Definition? At(string name, int build) => _structs.GetValueOrDefault(name)?.LastOrDefault(d => d.Build <= build);

    /// <summary>Whether nothing about reading a struct changed from one build to another, also not in the structs inside it.</summary>
    public bool IsSame(string name, int from, int to)
    {
        if (_same.TryGetValue((name, from, to), out var same)) return same;
        var (found, todo) = (new HashSet<string> { name }, new Queue<string>([name]));
        same = true;
        while (same && todo.TryDequeue(out var next))
        {
            var definition = At(next, from);
            same = definition == At(next, to);
            foreach (var other in definition?.Uses ?? []) if (found.Add(other)) todo.Enqueue(other);
        }
        return _same[(name, from, to)] = same;
    }

    /// <param name="type">See <see cref="Encode"/>.</param>
    public static IEnumerable<string> StructsIn(string type) => type.Split('{').Skip(1).Select(s => s[..s.IndexOf('}')]);

    /// <summary>Where each property of one build is in another; -1 when it is gone or holds something else.</summary>
    public int[] Moves(string name, int from, int to)
    {
        if (_moves.TryGetValue((name, from, to), out var moves)) return moves;
        var target = Of(name, to);
        return _moves[(name, from, to)] = [.. Of(name, from).Select(p => Array.IndexOf(target, p))];
    }

    private static readonly Lazy<PropertyLayouts> LoadedBuiltIn = new(LoadBuiltIn);
    public static PropertyLayouts BuiltIn => LoadedBuiltIn.Value;

    private static PropertyLayouts LoadBuiltIn()
    {
        using var stream = typeof(PropertyLayouts).Assembly.GetManifestResourceStream("property-layouts.tsv.gz")
                           ?? throw new InvalidOperationException("This build has no property layouts.");
        return Load(stream);
    }

    public static PropertyLayouts Load(Stream gzip)
    {
        var layouts = new PropertyLayouts();
        using var reader = new StreamReader(new GZipStream(gzip, CompressionMode.Decompress));
        while (reader.ReadLine() is { } line)
        {
            var c = line.Split('\t'); // build, name, id, parent, then name and type of each property
            var build = int.Parse(c[0]);
            if (!layouts._structs.TryGetValue(c[1], out var definitions)) layouts._structs[c[1]] = definitions = [];
            definitions.Add(new Definition(build, c[3], [.. c.Skip(4).Chunk(2).Select(p => new Property(p[0], p[1]))]));
            // A struct's id is marked. A class that never changed itself, but is another's parent, has none.
            if (c[2] != "") (c[2][0] == 's' ? layouts._structIds : layouts._classes)[Convert.ToUInt64(c[2].TrimStart('s'), 16)] = c[1];
            layouts.Current = Math.Max(layouts.Current, build);
        }
        return layouts;
    }

    /// <param name="usmaps">Oldest first; the last one must be the current game's.</param>
    /// <param name="paksFolder">The current game's, which says which of the structs are classes.</param>
    public static int Build(IReadOnlyList<string> usmaps, string paksFolder, string output)
    {
        var script = ScriptObjectsDatabase.Load(IoStoreReader.ExtractScriptObjects(paksFolder) ?? throw new InvalidDataException("global.utoc has no script objects."));
        var ids = script.GetAllScriptObjects().Where(o => o.Key.StartsWith("/Script/")).ToLookup(o => script.IsClass(new FPackageObjectIndex(o.Value)));
        Dictionary<string, ulong> ByName(bool isClass) => ids[isClass].OrderBy(o => isClass ? 0 : o.Key.Count(c => c == '/')).GroupBy(o => o.Key[(o.Key.LastIndexOf('/') + 1)..]).ToDictionary(g => g.Key, g => g.First().Value);
        var (classIds, structIds) = (ByName(true), ByName(false));
        var builds = usmaps.Select(f => new Usmap(f).Schemas.Values.Where(s => !s.Name.EndsWith("_C")).DistinctBy(s => s.Name).ToDictionary(s => s.Name)).ToList();
        var rows = builds.Select(b => b.ToDictionary(s => s.Key, s => Row(s.Value))).ToList();
        var needs = rows[^1].Keys.ToDictionary(n => n, n => builds.SelectMany(b => b.TryGetValue(n, out var s)
            ? s.Properties.Values.SelectMany(p => Structs(p.PropertyData)).Append(s.SuperType ?? "") : []).Where(rows[^1].ContainsKey).ToHashSet());
        var neededBy = needs.SelectMany(n => n.Value.Select(v => (User: n.Key, Used: v))).ToLookup(n => n.Used, n => n.User);

        // Classes whose files changed, also through a struct inside them, and then everything needed to read those.
        var changed = Reach(rows[^1].Keys.Where(n => rows.Any(r => r.TryGetValue(n, out var row) && row != rows[^1][n])), n => neededBy[n]);
        var classes = changed.Where(classIds.ContainsKey).ToHashSet();
        var keep = Reach([.. classes, .. rows[^1].Keys.Where(n => !classIds.ContainsKey(n))], n => needs[n]); // a blueprint can hold any struct

        var count = 0;
        using var writer = new StreamWriter(new GZipStream(File.Create(output), CompressionLevel.SmallestSize)) { NewLine = "\n" };
        foreach (var name in keep.Order(StringComparer.Ordinal))
            for (var i = 0; i < rows.Count; i++)
            {
                if (!rows[i].TryGetValue(name, out var row) || i > 0 && rows[i - 1].GetValueOrDefault(name) == row) continue;
                writer.WriteLine($"{i}\t{name}\t{Id(name)}\t{row}");
                count++;
            }
        return count;

        string Id(string name) => classes.Contains(name) ? classIds[name].ToString("X") : !classIds.ContainsKey(name) && structIds.TryGetValue(name, out var id) ? $"s{id:X}" : "";

        static HashSet<string> Reach(IEnumerable<string> from, Func<string, IEnumerable<string>> next)
        {
            var (found, todo) = (from.ToHashSet(), new Queue<string>());
            foreach (var name in found) todo.Enqueue(name);
            while (todo.TryDequeue(out var name))
                foreach (var other in next(name).Where(found.Add)) todo.Enqueue(other);
            return found;
        }

        static IEnumerable<string> Structs(UsmapPropertyData type) => type switch
        {
            UsmapStructData s => [Written(s)],
            UsmapMapData m => Structs(m.InnerType).Concat(Structs(m.ValueType)),
            UsmapArrayData a => Structs(a.InnerType),
            _ => [],
        };

        static string Row(UsmapSchema s) => string.Join('\t', Enumerable.Range(0, s.PropCount)
            .SelectMany(i => s.Properties.TryGetValue(i, out var p) ? new[] { p.ArrayIndex == 0 ? p.Name : $"{p.Name}[{p.ArrayIndex}]", Encode(p.PropertyData) } : [$"?{i}", "x"])
            .Prepend(s.SuperType ?? ""));
    }

    /// <summary>
    /// How a value is stored: a digit is its size in bytes, b a bool, o an object, p a soft object's path, d a delegate, n a name, s a string,
    /// {X} a struct, [ an array, * a set and : a map, followed by what they hold; x is anything else, which can't be read.
    /// </summary>
    /// <param name="inside">In an array, set or map. An enum's value is written as its name there.</param>
    private static string Encode(UsmapPropertyData type, bool inside = false) => type switch
    {
        UsmapStructData s => $"{{{Written(s)}}}",
        UsmapMapData m => ":" + Encode(m.InnerType, true) + Encode(m.ValueType, true),
        UsmapArrayData a => (a.Type == EPropertyType.SetProperty ? "*" : "[") + Encode(a.InnerType, true),
        UsmapEnumData when inside => "n",
        UsmapEnumData e => e.InnerType is null ? "1" : Encode(e.InnerType),
        _ => type.Type switch
        {
            EPropertyType.BoolProperty => "b",
            EPropertyType.ByteProperty or EPropertyType.Int8Property => "1",
            EPropertyType.Int16Property or EPropertyType.UInt16Property => "2",
            EPropertyType.IntProperty or EPropertyType.UInt32Property or EPropertyType.FloatProperty => "4",
            EPropertyType.Int64Property or EPropertyType.UInt64Property or EPropertyType.DoubleProperty => "8",
            EPropertyType.ObjectProperty or EPropertyType.WeakObjectProperty or EPropertyType.InterfaceProperty => "o",
            EPropertyType.SoftObjectProperty or EPropertyType.AssetObjectProperty => "p",
            EPropertyType.DelegateProperty => "d",
            EPropertyType.MulticastDelegateProperty => "[d",
            EPropertyType.NameProperty => "n",
            EPropertyType.StrProperty => "s",
            _ => "x",
        },
    };

    /// <summary>A handle to a Niagara type only means something in memory: files hold the type itself.</summary>
    private static string Written(UsmapStructData type) => type.StructType == "NiagaraTypeDefinitionHandle" ? "NiagaraTypeDefinition" : type.StructType;
}
