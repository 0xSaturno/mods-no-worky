using System.Buffers.Binary;
using System.Text;
using UAssetTool.IoStore;
using UAssetTool.ZenPackage;
using ZenHeaderVersion = UAssetTool.ZenPackage.EIoContainerHeaderVersion;

namespace ModFixer.Core;

/// <summary>
/// Points a packed (Zen) package at another texture by editing its header only. The imported package names are the
/// header's last section, so nothing else moves, and the exports (parameters, compiled shaders) stay byte for byte:
/// no mappings are needed and an older cook can't be misread.
/// </summary>
public static class ZenPatcher
{
    private const int HeaderSizeOffset = 4;
    private const ulong NameHashAlgorithm = 0xC1640000;

    public static FZenPackageHeader ReadHeader(byte[] package) => FZenPackageHeader.Deserialize(package, ZenHeaderVersion.NoExportInfo);

    /// <param name="start">The first 8 bytes of a package, or more.</param>
    public static int HeaderSize(ReadOnlySpan<byte> start) => BinaryPrimitives.ReadInt32LittleEndian(start[HeaderSizeOffset..]);

    /// <summary>Full package names the package imports, in import order.</summary>
    public static IReadOnlyList<string> ImportedNames(FZenPackageHeader header) =>
        [.. header.ImportedPackageNames.Zip(header.ImportedPackageNameNumbers, (name, number) => number == 0 ? name : $"{name}_{number - 1}")];

    /// <param name="redirects">Package names, e.g. <c>/Game/X/T_Old</c> → <c>/Game/X/T_New</c>. The object has its package's name.</param>
    /// <exception cref="InvalidDataException">The package does not import it the way we expect; nothing was changed.</exception>
    public static byte[] Redirect(byte[] package, IEnumerable<(string From, string To)> redirects)
    {
        var header = ReadHeader(package);
        var names = ImportedNames(header).ToList();
        var hashes = header.ImportedPublicExportHashes.ToArray();
        var imports = header.ImportMap.Where(i => i.IsPackageImport()).Select(i => i.GetPackageImport()).ToList();

        foreach (var (from, to) in redirects)
        {
            var index = names.FindIndex(n => n.Equals(from, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new InvalidDataException($"it does not use {Leaf(from)}");
            if (names.Contains(to, StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException($"it already uses {Leaf(to)}");

            foreach (var hash in imports.Where(i => i.ImportedPackageIndex == index).Select(i => i.ImportedPublicExportHashIndex).Distinct())
            {
                if (hashes[hash] != CityHash.CityHash64(Leaf(from))) throw new InvalidDataException($"it uses something else inside {Leaf(from)}");
                if (imports.Any(i => i.ImportedPublicExportHashIndex == hash && i.ImportedPackageIndex != index))
                    throw new InvalidDataException($"{Leaf(from)} shares its name with another import");
                hashes[hash] = CityHash.CityHash64(Leaf(to));
            }
            names[index] = to;
        }

        var summary = header.Summary;
        using var output = new MemoryStream(package.Length + 256);
        output.Write(package, 0, summary.ImportedPackageNamesOffset);
        WriteImportedNames(output, names);
        var headerSize = (uint) output.Length;
        output.Write(package, (int) summary.HeaderSize, package.Length - (int) summary.HeaderSize);

        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(HeaderSizeOffset), headerSize);
        for (var i = 0; i < hashes.Length; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(summary.ImportedPublicExportHashesOffset + i * 8), hashes[i]);
        return result;
    }

    /// <summary>FZenPackageImportedPackageNamesContainer: a name batch, then each name's FName number.</summary>
    private static void WriteImportedNames(Stream output, IReadOnlyList<string> fullNames)
    {
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        var names = fullNames.Select(SplitNumber).ToList();
        writer.Write(names.Count);
        if (names.Count == 0) return;

        bool Ascii(string s) => s.All(char.IsAscii);
        byte[] Bytes(string s, bool ascii) => (ascii ? Encoding.ASCII : Encoding.Unicode).GetBytes(s);
        writer.Write(names.Sum(n => Bytes(n.Name, Ascii(n.Name)).Length));
        writer.Write(NameHashAlgorithm);
        foreach (var (name, _) in names)
        {
            var lower = Bytes(name.ToLowerInvariant(), Ascii(name));
            writer.Write(CityHash.CityHash64(lower, 0, lower.Length));
        }
        foreach (var (name, _) in names)
            writer.Write(BinaryPrimitives.ReverseEndianness((short) (Ascii(name) ? name.Length : short.MinValue + name.Length)));
        foreach (var (name, _) in names) writer.Write(Bytes(name, Ascii(name)));
        foreach (var (_, number) in names) writer.Write(number);
    }

    /// <summary>FName's own split: <c>T_Body_1064</c> is <c>T_Body</c> with number 1065; a leading zero keeps it whole.</summary>
    private static (string Name, int Number) SplitNumber(string name)
    {
        var digits = name.Length;
        while (digits > 0 && char.IsAsciiDigit(name[digits - 1])) digits--;
        var count = name.Length - digits;
        if (count is 0 or > 9 || digits < 2 || name[digits - 1] != '_' || (count > 1 && name[digits] == '0')) return (name, 0);
        return (name[..(digits - 1)], int.Parse(name.AsSpan(digits)) + 1);
    }

    private static string Leaf(string package) => package[(package.LastIndexOf('/') + 1)..];
}
