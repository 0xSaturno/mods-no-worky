using System.Buffers.Binary;
using UAssetTool.ZenPackage;

namespace ModFixer.Core;

/// <summary>
/// Updates a packed (Zen) package made for an older game whose classes had other properties since (<see cref="PropertyLayouts"/>).
/// Only the lists saying which properties follow are rewritten; every value stays byte for byte, but for a few the game dropped (<see cref="Gone"/>).
/// </summary>
public static class LayoutPatcher
{
    private const uint Unversioned = 0x2000, ClassDefaultObject = 0x10; // package and object flags
    private const int ExportMapEntrySize = 72, MaxRun = 127;

    /// <summary>The game picks a Spine skeleton's reader by its format. Files from before it had one don't say, and nothing shows the game copes.</summary>
    private const string Skeleton = "SpineSkeletonDataAsset", SkeletonFormat = "SkeletonDataFormat", NoFormat = "it doesn't say which format it is in";

    /// <summary>Structs that write themselves, always in the same size.</summary>
    private static readonly Dictionary<string, int> PlainStructs = new()
    {
        ["Vector"] = 24, ["Vector2D"] = 16, ["Vector4"] = 32, ["Quat"] = 32, ["Rotator"] = 24, ["Plane"] = 32, ["Matrix"] = 128,
        ["Vector3f"] = 12, ["Vector2f"] = 8, ["Vector4f"] = 16, ["Quat4f"] = 16, ["Rotator3f"] = 12, ["Vector_NetQuantize"] = 24,
        ["Box"] = 49, ["Box2D"] = 33, ["Color"] = 4, ["LinearColor"] = 16, ["Guid"] = 16, ["IntPoint"] = 8, ["IntVector"] = 12, ["IntVector4"] = 16,
        ["FrameNumber"] = 4, ["MovieSceneFrameRange"] = 10, ["DateTime"] = 8, ["Timespan"] = 8, ["RichCurveKey"] = 27, ["SmartName"] = 8,
        ["PerPlatformInt"] = 8, ["PerPlatformFloat"] = 8, ["PerPlatformBool"] = 8, ["DeprecateSlateVector2D"] = 8,
    };

    /// <summary>Structs that write themselves out of other values.</summary>
    private static readonly Dictionary<string, string[]> OwnStructs = new()
    {
        ["SoftObjectPath"] = ["p"], ["SoftClassPath"] = ["p"], ["GameplayTagContainer"] = ["[n"],
        ["NiagaraVariableBase"] = ["n", "{NiagaraTypeDefinition}"], ["KeyHandleMap"] = [], ["SkinWeaponOverlayMaterial"] = ["o", "[4"],
        ["NiagaraVariable"] = ["n", "{NiagaraTypeDefinition}", "[1"],
        ["NiagaraVariableWithOffset"] = ["n", "{NiagaraTypeDefinition}", "4"],
    };

    /// <summary>Whether the package holds anything that could be from an older game. Needs its header only.</summary>
    public static bool Concerns(FZenPackageHeader header, PropertyLayouts layouts) =>
        IsUnversioned(header) ? header.ExportMap.Any(e => layouts.ClassOf(e.ClassIndex) is not null || e.ClassIndex.IsExport() || e.ClassIndex.IsPackageImport()) // or a blueprint's
            : header.ExportMap.Any(e => layouts.ClassOf(e.ClassIndex) == Skeleton) && !header.NameMap.Contains(SkeletonFormat); // it has its properties' names

    internal static bool IsUnversioned(FZenPackageHeader header) => (header.Summary.PackageFlags & Unversioned) != 0;

    /// <summary>Properties the game dropped that no longer matter, and what took their place. Losing any other could show, so that takes the mod's maker.</summary>
    private static readonly Dictionary<string, string?> Gone = new()
    {
        ["SpineAtlasAsset.atlasFileName"] = null, ["BlendParameter.DisplayName"] = null,
        [Skeleton + ".skeletonDataFileName"] = SkeletonFormat,
    };

    /// <summary>Classes that write nothing after their properties, so anything left over means the object is from another build.</summary>
    private static readonly HashSet<string> OnlyProperties = ["SpineAtlasAsset", Skeleton];

    /// <summary>The package as the current game writes it, or null when it already is, or when nothing in it ever changed.</summary>
    /// <param name="theirs">The game's own version of it. A file can make sense in several builds; then the one that leaves most of it like the game's is right.</param>
    /// <param name="read">The package with an id, for objects made from a blueprint in it.</param>
    /// <exception cref="InvalidDataException">It can't be read in any version, so there is no telling.</exception>
    /// <exception cref="NotSupportedException">Only older games can read it, but it can't be brought up to date.</exception>
    public static byte[]? Update(byte[] package, FZenPackageHeader header, PropertyLayouts layouts, Func<byte[]?> theirs, Func<ulong, byte[]?> read)
    {
        if (!Concerns(header, layouts)) return null;
        if (!IsUnversioned(header)) throw new NotSupportedException(NoFormat);
        var types = Types(package, header, layouts, read);
        var builds = Readers(package, header, types, layouts);
        // An object no version can read says nothing, and must not hide what the others say.
        var told = types.Zip(builds, (type, reads) => reads.Contains(true) ? type : null).ToArray();
        var untold = types.Where((type, i) => type is not null && told[i] is null).ToList();
        if (untold.Count > 0 && told.All(t => t is null)) Convert(package, header, types, layouts, layouts.Current, layouts.Current); // says why

        var ways = new List<byte[]>(); // newest build first
        string? stuck = null; // why it can't be updated from a build that does read it
        for (var build = layouts.Current; build >= 0; build--)
        {
            if (!Fits(told, builds, build)) continue;
            try
            {
                if (untold.Find(t => !IsSame(t!.Value, layouts, build, layouts.Current)) is var (changed, _)) throw new InvalidDataException($"its {changed} can't be read");
                var way = Convert(package, header, told, layouts, build, layouts.Current);
                if (!ways.Any(w => w.AsSpan().SequenceEqual(way))) ways.Add(way);
            }
            catch (InvalidDataException ex)
            {
                stuck ??= ex.Message;
            }
        }
        if (ways.Count == 0 && stuck is null) Convert(package, header, told, layouts, layouts.Current, layouts.Current); // says what the current game would trip over
        if (ways.Count == 1 && ways[0] == package) return null;
        var game = theirs();
        if (game is not null)
        {
            // When the game's own can't be read, an old layout that fits is a coincidence.
            var own = ZenPatcher.ReadHeader(game);
            var ofGame = Types(game, own, layouts, read);
            if (!Fits(ofGame, Readers(game, own, ofGame, layouts), layouts.Current)) throw new InvalidDataException("the game's own can't be read");
        }
        if (ways.Count == 0) throw new NotSupportedException(stuck);

        (int, int) Likeness(byte[] way) => game is null ? (0, 0) : Alike(way, game);
        var alike = ways.Select(Likeness).ToList();
        var best = ways[alike.IndexOf(alike.Max())];
        if (best == package) return null;
        // A build it can't be updated from is as likely as the others, unless updating made it more like the game's.
        if (alike.Count(a => a == alike.Max()) > 1 || stuck is not null && alike.Max().CompareTo(Likeness(package)) <= 0)
            throw new NotSupportedException("it could be from several versions of the game");
        return best;
    }

    /// <summary>Whether a build reads every object that any build reads.</summary>
    private static bool Fits((string, PropertyLayouts.Property[])?[] types, bool[][] builds, int build) =>
        types.Zip(builds).All(o => o.First is null || !o.Second.Contains(true) || o.Second[build]);

    /// <summary>For each object, which builds can read it.</summary>
    private static bool[][] Readers(byte[] package, FZenPackageHeader header, (string Native, PropertyLayouts.Property[] Added)?[] types, PropertyLayouts layouts)
    {
        return [.. types.Select((type, i) =>
        {
            var builds = new bool[layouts.Current + 1];
            if (type is { } known)
                for (var build = 0; build < builds.Length; build++)
                    builds[build] = build > 0 && IsSame(known, layouts, build - 1, build) ? builds[build - 1] : Reads(i, known, build);
            return builds;
        })];

        bool Reads(int index, (string, PropertyLayouts.Property[]) type, int build)
        {
            try
            {
                ReadObject(package, header, index, type, layouts, build, build, []);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }
    }

    private static bool IsSame((string Native, PropertyLayouts.Property[] Added) type, PropertyLayouts layouts, int from, int to) =>
        layouts.IsSame(type.Native, from, to) && type.Added.SelectMany(p => PropertyLayouts.StructsIn(p.Type)).All(s => layouts.IsSame(s, from, to));

    /// <summary>How many objects are the same in both. Then how far each is the same: one the mod edited still starts with the same list of properties.</summary>
    private static (int, int) Alike(byte[] package, byte[] other)
    {
        var pairs = Objects(package).Zip(Objects(other)).ToList();
        return (pairs.Count(o => o.First.Span.SequenceEqual(o.Second.Span)), pairs.Sum(o => o.First.Span.CommonPrefixLength(o.Second.Span)));

        static IEnumerable<ReadOnlyMemory<byte>> Objects(byte[] data)
        {
            var header = ZenPatcher.ReadHeader(data);
            return header.ExportMap.Select(e => (ReadOnlyMemory<byte>) data.AsMemory((int) header.Summary.HeaderSize + (int) e.CookedSerialOffset, (int) e.CookedSerialSize));
        }
    }

    /// <summary>Rewrites a package from one build's layout to another's.</summary>
    /// <exception cref="InvalidDataException">It isn't from that build, or the other one can't hold it.</exception>
    public static byte[] Convert(byte[] package, FZenPackageHeader header, PropertyLayouts layouts, int from, int to, Func<ulong, byte[]?> read) =>
        Convert(package, header, Types(package, header, layouts, read), layouts, from, to);

    /// <summary>For each object, the game's class it is of and what blueprints added to that. Null when there is nothing to update in it.</summary>
    private static (string Native, PropertyLayouts.Property[] Added)?[] Types(byte[] package, FZenPackageHeader header, PropertyLayouts layouts, Func<ulong, byte[]?> read)
    {
        var known = header.ExportMap.Select(e => e.ClassIndex).DistinctBy(c => c.Value).ToDictionary(c => c.Value, c => Blueprints.Resolve(package, header, c, layouts, read));
        return [.. header.ExportMap.Select(e => known[e.ClassIndex.Value])];
    }

    private static byte[] Convert(byte[] package, FZenPackageHeader header, (string Native, PropertyLayouts.Property[] Added)?[] types, PropertyLayouts layouts, int from, int to)
    {
        var start = (int) header.Summary.HeaderSize;
        var edits = new List<(int At, int Length, byte[] New, bool Matters)>();
        for (var i = 0; i < types.Length; i++)
            if (types[i] is { } type) ReadObject(package, header, i, type, layouts, from, to, edits);
        if (!edits.Any(e => e.Matters)) return package;

        edits.Sort((a, b) => a.At.CompareTo(b.At));
        var grows = edits.Any(e => e.New.Length != e.Length);
        if (grows && header.BulkData.Count > 0) throw new InvalidDataException("it has data at fixed places");

        using var output = new MemoryStream(package.Length + 64);
        var done = 0;
        foreach (var (at, length, bytes, _) in edits)
        {
            output.Write(package, done, at - done);
            output.Write(bytes);
            done = at + length;
        }
        output.Write(package, done, package.Length - done);

        var result = output.ToArray();
        if (!grows) return result;
        for (var i = 0; i < header.ExportMap.Count; i++)
        {
            var (offset, size) = ((long) header.ExportMap[i].CookedSerialOffset, (long) header.ExportMap[i].CookedSerialSize);
            long Growth(long until) => edits.Where(e => e.At < start + until).Sum(e => (long) e.New.Length - e.Length);
            var entry = result.AsSpan(header.Summary.ExportMapOffset + i * ExportMapEntrySize);
            BinaryPrimitives.WriteInt64LittleEndian(entry, offset + Growth(offset));
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..], size + Growth(offset + size) - Growth(offset));
        }
        return result;
    }

    private static void ReadObject(byte[] package, FZenPackageHeader header, int index, (string Native, PropertyLayouts.Property[] Added) type, PropertyLayouts layouts, int from, int to, List<(int, int, byte[], bool)> edits)
    {
        var export = header.ExportMap[index];
        new Export(package, (int) header.Summary.HeaderSize + (int) export.CookedSerialOffset, (int) export.CookedSerialSize, header, layouts, from, to, edits)
            .Read(type.Native, type.Added, (export.ObjectFlags & ClassDefaultObject) != 0);
    }

    /// <summary>Reads one object's properties. Any value that makes no sense means the object is from another build.</summary>
    private sealed class Export(byte[] data, int start, int size, FZenPackageHeader header, PropertyLayouts layouts, int from, int to, List<(int, int, byte[], bool)> edits)
    {
        private readonly int _end = Math.Min(start + size, data.Length);
        private int _at = start;
        private string _where = "";

        public void Read(string type, PropertyLayouts.Property[] added, bool isDefault)
        {
            Properties(type, added);
            if (!isDefault && Bool32()) Skip(16); // an object may have a guid
            if (OnlyProperties.Contains(type) && _at != _end) throw Wrong();
            if (type != "StaticMesh") return;
            // Wrong bounds can look fine. After them come two flag bytes, "cooked", and the collision and navigation objects.
            Skip(2);
            if (!Bool32()) throw Wrong();
            Object();
            Object();
        }

        /// <summary>FUnversionedHeader: runs of (skipped, present) properties, then a bit for each present one of a run that holds zeroes.</summary>
        /// <param name="added">What blueprints put before the properties of the type.</param>
        private void Properties(string type, params PropertyLayouts.Property[] added)
        {
            var (headerAt, index, masked) = (_at, 0, 0);
            var present = new List<(int Index, bool Masked)>();
            for (var last = false; !last;)
            {
                var run = BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
                last = (run & 0x100) != 0;
                // Unreal only writes a run without properties when it is the only one, or full.
                if (run >> 9 == 0 && (run & MaxRun) != MaxRun && !(last && _at == headerAt + 2)) throw Wrong();
                index += run & MaxRun;
                for (var n = run >> 9; n > 0; n--) present.Add((index++, (run & 0x80) != 0));
                if ((run & 0x80) != 0) masked += run >> 9;
            }
            var mask = Take(masked == 0 ? 0 : masked <= 8 ? 1 : masked <= 16 ? 2 : (masked + 31) / 32 * 4);
            var bit = 0;
            var zero = new bool[present.Count];
            for (var i = 0; i < zero.Length; i++)
                if (present[i].Masked) zero[i] = (mask[bit / 8] >> bit++ % 8 & 1) != 0;

            PropertyLayouts.Property[] properties = [.. added, .. layouts.Of(type, from)];
            if (present.Count > 0 && index > properties.Length) throw Wrong();
            var (moved, movedZero) = (present.Select(p => p.Index).ToList(), zero.ToList()); // as in the new layout
            var gone = new HashSet<int>();
            if (from != to)
            {
                var moves = layouts.Moves(type, from, to);
                PropertyLayouts.Property[] target = [.. added, .. layouts.Of(type, to)];
                (moved, movedZero) = ([], []);
                for (var i = 0; i < zero.Length; i++)
                {
                    var place = present[i].Index < added.Length ? present[i].Index : moves[present[i].Index - added.Length] is >= 0 and var move ? move + added.Length : -1;
                    if (place < 0 && Gone.TryGetValue($"{type}.{properties[present[i].Index].Name}", out var successor))
                    {
                        gone.Add(i);
                        if (successor is null) continue;
                        if (!zero[i]) place = Array.FindIndex(target, p => p.Name == successor);
                    }
                    moved.Add(place);
                    movedZero.Add(zero[i]);
                }
                if (moved.Contains(-1) || moved.Zip(moved.Skip(1)).Any(m => m.First >= m.Second)) throw new InvalidDataException($"{type} works differently now");
                // Not by its bytes: some tools write the same list in more pieces than Unreal does, which says nothing about its age.
                var isMoved = !moved.SequenceEqual(present.Select(p => p.Index));
                // Unreal writes an empty one as the number of properties there are. The game never looks at that, and has wrong ones itself.
                if (isMoved || present.Count == 0 && index == Math.Min(properties.Length, MaxRun)) edits.Add((headerAt, _at - headerAt, Header(moved, [.. movedZero], target.Length), isMoved));
            }
            if (type == Skeleton && Array.FindIndex(layouts.Of(type, to), p => p.Name == SkeletonFormat) is >= 0 and var format && !moved.Where((_, i) => !movedZero[i]).Contains(format))
                throw new InvalidDataException(NoFormat);
            for (var i = 0; i < zero.Length; i++)
            {
                if (zero[i]) continue;
                _where = $"{type}.{properties[present[i].Index].Name}";
                var valueAt = _at;
                Value(properties[present[i].Index].Type);
                if (gone.Contains(i)) edits.Add((valueAt, _at - valueAt, Gone[_where] is null ? [] : [FormatByName(valueAt)], true));
            }
        }

        /// <summary>ESpineSkeletonDataFormat: 1 is Json, 2 is Binary. The game used to tell by the file's name.</summary>
        private byte FormatByName(int nameAt) =>
            header.NameMap[BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(nameAt))].Contains(".json", StringComparison.OrdinalIgnoreCase) ? (byte) 1 : (byte) 2;

        /// <summary>Written exactly as Unreal does.</summary>
        private static byte[] Header(List<int> present, bool[] zero, int properties)
        {
            var runs = new List<(int Skip, int First, int Count)> { (present.Count > 0 ? 0 : Math.Min(properties, MaxRun), 0, 0) };
            var next = 0;
            for (var i = 0; i < present.Count; i++)
            {
                for (; next < present[i]; next++)
                    if (runs[^1].Count > 0 || runs[^1].Skip == MaxRun) runs.Add((1, i, 0));
                    else runs[^1] = runs[^1] with { Skip = runs[^1].Skip + 1 };
                if (runs[^1].Count == MaxRun) runs.Add((0, i, 0));
                runs[^1] = (runs[^1].Skip, runs[^1].Count == 0 ? i : runs[^1].First, runs[^1].Count + 1);
                next++;
            }

            using var output = new MemoryStream();
            var mask = new List<bool>();
            for (var i = 0; i < runs.Count; i++)
            {
                var (skip, first, count) = runs[i];
                var zeroes = zero.AsSpan(first, count);
                var any = zeroes.Contains(true);
                if (any) mask.AddRange(zeroes);
                output.Write(BitConverter.GetBytes((ushort) (skip | (any ? 0x80 : 0) | (i == runs.Count - 1 ? 0x100 : 0) | count << 9)));
            }
            var bytes = new byte[mask.Count == 0 ? 0 : mask.Count <= 8 ? 1 : mask.Count <= 16 ? 2 : (mask.Count + 31) / 32 * 4];
            for (var i = 0; i < mask.Count; i++)
                if (mask[i]) bytes[i / 8] |= (byte) (1 << i % 8);
            output.Write(bytes);
            return output.ToArray();
        }

        /// <param name="type">See <see cref="PropertyLayouts"/>.</param>
        private void Value(ReadOnlySpan<char> type)
        {
            switch (type[0])
            {
                case 'b':
                    if (Take(1)[0] > 1) throw Wrong();
                    break;
                case 'o': Object(); break;
                case 'n': Name(); break;
                case 's': String(); break;
                case 'p':
                    Name();
                    Name();
                    String();
                    break;
                case 'd':
                    Object();
                    Name();
                    break;
                case '*':
                    for (var n = Count(); n > 0; n--) Value(type[1..]); // values to remove
                    goto case '[';
                case '[':
                    for (var n = Count(); n > 0; n--) Value(type[1..]);
                    break;
                case ':':
                    for (var n = Count(); n > 0; n--) Value(type[1..]); // keys to remove
                    for (var n = Count(); n > 0; n--)
                    {
                        Value(type[1..]);
                        Value(type[(1 + LengthOf(type[1..]))..]);
                    }
                    break;
                case '{': Struct(type[1..type.IndexOf('}')].ToString()); break;
                case >= '1' and <= '8': Skip(type[0] - '0'); break;
                default: throw new InvalidDataException($"{_where} can't be read");
            }
        }

        private static int LengthOf(ReadOnlySpan<char> type) => type[0] switch
        {
            '{' => type.IndexOf('}') + 1,
            '[' or '*' => 1 + LengthOf(type[1..]),
            ':' => 1 + LengthOf(type[1..]) + LengthOf(type[(1 + LengthOf(type[1..]))..]),
            _ => 1,
        };

        private void Struct(string name)
        {
            if (PlainStructs.TryGetValue(name, out var size)) Skip(size);
            else if (OwnStructs.TryGetValue(name, out var values))
                foreach (var value in values) Value(value);
            else
            {
                if (name == "MaterialOverrideNanite" && Bool32()) Object();
                Properties(name);
            }
        }

        private int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        private bool Bool32() => Int() is var value and (0 or 1) ? value == 1 : throw Wrong();

        private int Count() => Int() is var count && count >= 0 && count <= _end - _at ? count : throw Wrong();

        private void Object()
        {
            var index = Int();
            if (index > header.ExportMap.Count || index < -header.ImportMap.Count) throw Wrong();
        }

        private void Name()
        {
            var name = Take(8);
            if (BinaryPrimitives.ReadInt32LittleEndian(name) is var index && (index < 0 || index >= header.NameMap.Count) || BinaryPrimitives.ReadInt32LittleEndian(name[4..]) < 0) throw Wrong();
        }

        private void String()
        {
            var length = Int();
            Skip(length is < 0 and > int.MinValue / 2 ? -length * 2 : length);
        }

        private void Skip(int count) => Take(count);

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || _at < 0 || count > _end - _at) throw Wrong();
            _at += count;
            return data.AsSpan(_at - count, count);
        }

        private InvalidDataException Wrong() => new($"{_where} makes no sense");
    }
}
