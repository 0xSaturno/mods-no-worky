using System.Buffers.Binary;
using UAssetTool.ZenPackage;
using Property = ModFixer.Core.PropertyLayouts.Property;

namespace ModFixer.Core;

/// <summary>
/// What a blueprint adds to the game's class it is made from. Its own properties, then those of the blueprints it is made from, count before
/// the game's, and only the blueprints themselves list them.
/// </summary>
internal static class Blueprints
{
    private const int MaxParents = 32; // the game's have 5 at most; more means they go in a circle

    /// <summary>The game's class under a class, and what blueprints added on the way. Null when the game's never changed, or a blueprint can't be read.</summary>
    /// <param name="read">The package with an id, for blueprints made from another one.</param>
    public static (string Native, Property[] Added)? Resolve(byte[] package, FZenPackageHeader header, FPackageObjectIndex type, PropertyLayouts layouts, Func<ulong, byte[]?> read, int parents = 0)
    {
        if (type.IsScriptImport()) return layouts.ClassOf(type) is { } native ? (native, []) : null;
        if (type.IsNull() || parents > MaxParents) return null;
        var at = type.IsExport() ? (int) type.GetExportIndex() : -1;
        if (type.IsPackageImport())
        {
            var (from, hash) = type.GetPackageImport();
            if (from >= header.ImportedPackages.Count || hash >= header.ImportedPublicExportHashes.Count || read(header.ImportedPackages[from]) is not { } other) return null;
            var wanted = header.ImportedPublicExportHashes[hash];
            (package, header) = (other, ZenPatcher.ReadHeader(other));
            at = header.ExportMap.FindIndex(e => e.PublicExportHash == wanted);
        }
        if (at < 0 || at >= header.ExportMap.Count) return null;
        var self = header.ExportMap[at];
        return Resolve(package, header, self.SuperIndex, layouts, read, parents + 1) is { } parent && Own(package, header, self, layouts) is { } own
            ? (parent.Native, [.. own, .. parent.Added]) : null;
    }

    /// <summary>
    /// UStruct: the parent, the functions, the properties, no code, and for a class its functions again. That stands behind the class's own
    /// settings, which would take a layout to read, so it is looked for instead: all of that fits in one place only.
    /// </summary>
    private static Property[]? Own(byte[] package, FZenPackageHeader header, FExportMapEntry self, PropertyLayouts layouts)
    {
        var parent = self.SuperIndex.IsExport() ? (int) self.SuperIndex.GetExportIndex() + 1 : -1 - header.ImportMap.FindIndex(i => i.Value == self.SuperIndex.Value);
        if (parent == 0) return null;
        var start = (int) header.Summary.HeaderSize + (int) self.CookedSerialOffset;
        var data = package.AsMemory(start, (int) self.CookedSerialSize);
        for (var at = 0; at + 4 <= data.Length; at++)
            if (BinaryPrimitives.ReadInt32LittleEndian(data.Span[at..]) == parent && new Fields(data[(at + 4)..], header, layouts).Read() is { } own) return own;
        return null;
    }

    private sealed class Fields(ReadOnlyMemory<byte> data, FZenPackageHeader header, PropertyLayouts layouts)
    {
        private int _at;

        public Property[]? Read()
        {
            try
            {
                var functions = Int();
                if (functions < 0 || functions > header.ExportMap.Count) return null;
                for (var i = 0; i < functions; i++)
                    if (Int() is var function && (function <= 0 || function > header.ExportMap.Count)) return null;
                var own = new List<Property>();
                for (var n = Int(); n > 0; n--)
                {
                    var (name, type, count) = Field();
                    for (var i = 0; i < count; i++) own.Add(new Property(name, type));
                }
                return Int() == 0 && Int() == 0 && Int() == functions ? [.. own] : null;
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        /// <summary>FField and FProperty. The type is as in <see cref="PropertyLayouts"/>.</summary>
        /// <param name="inside">In an array, set or map. An enum's value is written as its name there.</param>
        private (string Name, string Type, int Count) Field(bool inside = false)
        {
            var type = Name();
            var name = Name();
            Skip(4); // object flags
            var count = Int();
            if (count is < 1 or > 4096) throw Wrong();
            Skip(4 + 8 + 2 + 8 + 1); // size, flags, and how it is replicated
            return (name, Rest(type, inside), count);
        }

        private string Rest(string type, bool inside)
        {
            switch (type)
            {
                case "BoolProperty": return After(6, "b");
                case "Int8Property": return "1";
                case "ByteProperty": return Int() != 0 && inside ? "n" : "1"; // its enum, if any
                case "Int16Property" or "UInt16Property": return "2";
                case "IntProperty" or "UInt32Property" or "FloatProperty": return "4";
                case "Int64Property" or "UInt64Property" or "DoubleProperty": return "8";
                case "NameProperty": return "n";
                case "StrProperty": return "s";
                case "TextProperty": return "x";
                case "FieldPathProperty": return After(8, "x");
                case "ObjectProperty" or "WeakObjectProperty" or "InterfaceProperty": return After(4, "o");
                case "ClassProperty": return After(8, "o");
                case "SoftObjectProperty": return After(4, "p");
                case "SoftClassProperty": return After(8, "p");
                case "LazyObjectProperty": return After(4, "x");
                case "DelegateProperty": return After(4, "d");
                case "MulticastInlineDelegateProperty": return After(4, "[d");
                case "MulticastSparseDelegateProperty": return After(4, "x");
                case "EnumProperty":
                    Skip(4);
                    return Field().Type is var number && inside ? "n" : number;
                case "ArrayProperty": return "[" + Field(true).Type;
                case "SetProperty": return "*" + Field(true).Type;
                case "MapProperty": return ":" + Field(true).Type + Field(true).Type;
                case "StructProperty":
                    var import = -1 - Int();
                    return import >= 0 && import < header.ImportMap.Count && layouts.StructOf(header.ImportMap[import]) is { } name ? $"{{{name}}}" : "x";
                default: throw Wrong();
            }
        }

        private string After(int size, string type)
        {
            Skip(size);
            return type;
        }

        private string Name()
        {
            var index = Int();
            Skip(4);
            return index >= 0 && index < header.NameMap.Count ? header.NameMap[index] : throw Wrong();
        }

        private int Int()
        {
            Skip(4);
            return BinaryPrimitives.ReadInt32LittleEndian(data.Span[(_at - 4)..]);
        }

        private void Skip(int count) => _at = _at + count <= data.Length ? _at + count : throw Wrong();

        private static InvalidDataException Wrong() => new("not a blueprint's properties");
    }
}
