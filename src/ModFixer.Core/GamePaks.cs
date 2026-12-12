using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UAssetTool.IoStore;

namespace ModFixer.Core;

/// <summary>
/// The installed game's packages, read block by block straight from disk: only package ids are kept in memory. UAssetTool's
/// IoStoreReader loads a container's whole table of contents, about a gigabyte for the character one.
/// </summary>
public sealed partial class GamePaks : IDisposable
{
    /// <summary>Shipping key for Marvel Rivals containers, the same one UAssetTool uses.</summary>
    internal static readonly byte[] AesKey = Convert.FromHexString("0C263D8C22DCB085894899C3A3796383E9BF9DE0CBFB08C9BF2DEF2E84F29D74");

    private readonly List<string> _containers;
    private readonly Dictionary<int, Container> _open = [];
    private readonly Dictionary<ulong, (int Container, int Entry)> _packages = new(700_000);
    private readonly Dictionary<ulong, (int Container, int Entry)> _bulkData = new(700_000);
    private readonly Dictionary<ulong, (int Container, int Entry)> _shaderLibraries = [];
    private HashSet<string>? _shaderMaps;

    public int PackageCount => _packages.Count;

    /// <summary>The game's files are packed with Oodle, which isn't ours to ship: it is downloaded once, and checked before every use.</summary>
    public static bool NeedsOodle => OodleCompression.NeedsDownload;

    public GamePaks(string paksFolder)
    {
        if (!OodleCompression.IsAvailable)
            throw new InvalidOperationException("I couldn't download Oodle, which I need to read the game's files. Check your internet connection and try again.");
        _containers = [.. Files(paksFolder).OrderByDescending(PatchNumber)]; // newest patch wins over older ones and the base containers
        for (var i = 0; i < _containers.Count; i++)
            foreach (var (type, id, entry) in ReadChunkIds(_containers[i]))
                (type switch { EIoChunkType.ExportBundleData => _packages, EIoChunkType.BulkData => _bulkData, _ => _shaderLibraries }).TryAdd(id, (i, entry));
        if (_packages.Count == 0) throw new InvalidDataException("No game files were found in that folder.");
    }

    private static IEnumerable<string> Files(string paksFolder)
    {
        // The launcher's hotfixes live outside the install, and the game mounts them too.
        var hotfixes = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Marvel", "Saved");
        return Directory.GetFiles(paksFolder, "*.utoc")
            .Concat(Directory.Exists(hotfixes)
                ? Directory.GetFiles(hotfixes, "Patch_*.utoc", SearchOption.AllDirectories).Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "lite_paks")
                : []);
    }

    /// <summary>When the game last changed on this computer.</summary>
    public static DateTime LastUpdate(string paksFolder) => Files(paksFolder).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max();

    /// <summary>Whether the game still has the compiled shaders a material asks for. Every game update can replace them all.</summary>
    public bool HasShaders(string shaderMap)
    {
        if (_shaderMaps is null)
        {
            _shaderMaps = [];
            foreach (var at in _shaderLibraries.Values)
            {
                // FIoStoreShaderCodeArchive: version, then the count and the 20-byte hashes of the shader maps.
                var library = Read(at);
                if (BinaryPrimitives.ReadInt32LittleEndian(library) != 1)
                {
                    _shaderMaps.Clear(); // a format this doesn't know: then no mod is called old. `modfixer-cli check` tells.
                    break;
                }
                var count = BinaryPrimitives.ReadInt32LittleEndian(library.AsSpan(4));
                for (var i = 0; i < count; i++) _shaderMaps.Add(Convert.ToHexString(library, 8 + i * 20, 20));
            }
        }
        return _shaderMaps.Count == 0 || _shaderMaps.Contains(shaderMap);
    }

    public bool Has(ulong package) => _packages.ContainsKey(package);

    public byte[]? Read(ulong package) => _packages.TryGetValue(package, out var at) ? Read(at) : null;

    /// <summary>The big data a package keeps beside it, such as a texture's larger sizes.</summary>
    public byte[]? ReadBulk(ulong package) => _bulkData.TryGetValue(package, out var at) ? Read(at) : null;

    private byte[] Read((int Container, int Entry) at)
    {
        if (!_open.TryGetValue(at.Container, out var container)) _open[at.Container] = container = new Container(_containers[at.Container]);
        return container.Read(at.Entry);
    }

    private static long PatchNumber(string file) =>
        long.TryParse(PatchName().Match(Path.GetFileName(file)).Groups[1].Value, out var number) ? number : 0;

    /// <summary>FIoStoreTocHeader (magic 16, version 4, header size, entry count), then 12-byte chunk ids whose last byte is the type.</summary>
    private static IEnumerable<(EIoChunkType Type, ulong Id, int Entry)> ReadChunkIds(string utoc)
    {
        byte[] ids;
        using (var file = File.OpenRead(utoc))
        {
            var header = new byte[28];
            file.ReadExactly(header);
            ids = new byte[checked((int) BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24)) * 12)];
            file.Position = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
            file.ReadExactly(ids);
        }
        for (var i = 0; i < ids.Length; i += 12)
            if ((EIoChunkType) ids[i + 11] is var type and (EIoChunkType.ExportBundleData or EIoChunkType.BulkData or EIoChunkType.ShaderCodeLibrary))
                yield return (type, BinaryPrimitives.ReadUInt64LittleEndian(ids.AsSpan(i)), i / 12);
    }

    public void Dispose()
    {
        foreach (var container in _open.Values) container.Dispose();
        _open.Clear();
    }

    /// <summary>One .utoc/.ucas pair (UE 5.3 layout): looks up a chunk's blocks in the table of contents on disk and unpacks them.</summary>
    private sealed class Container : IDisposable
    {
        private const byte Encrypted = 2;

        private readonly FileStream _toc, _cas;
        private readonly long _lengths, _blocks;
        private readonly uint _blockSize;
        private readonly bool _encrypted;

        public Container(string utoc)
        {
            _toc = File.OpenRead(utoc);
            _cas = File.OpenRead(Path.ChangeExtension(utoc, ".ucas"));
            var h = At(_toc, 0, 100);
            uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(offset));
            if (U32(52) != 1) throw new InvalidDataException("This game file is split in parts, which isn't supported.");
            _lengths = U32(20) + U32(24) * 12L;
            _blocks = _lengths + U32(24) * 10L + (U32(84) + U32(96)) * 4L; // after the perfect hash seeds and their overflow
            _blockSize = U32(44);
            _encrypted = (h[80] & Encrypted) != 0;
        }

        public byte[] Read(int entry)
        {
            var place = At(_toc, _lengths + entry * 10L, 10); // two 40-bit big-endian numbers: offset, length
            static long U40(ReadOnlySpan<byte> b) => (long) b[0] << 32 | BinaryPrimitives.ReadUInt32BigEndian(b[1..]);
            var (offset, result) = (U40(place), new byte[U40(place.AsSpan(5))]);

            var done = 0;
            for (var block = offset / _blockSize; done < result.Length; block++)
            {
                var b = At(_toc, _blocks + block * 12, 12); // offset 40 bits, packed size 24, size 24, method 8
                var position = BinaryPrimitives.ReadInt64LittleEndian(b) & 0xFF_FFFF_FFFF;
                var packed = b[5] | b[6] << 8 | b[7] << 16;
                var size = b[8] | b[9] << 8 | b[10] << 16;
                var data = At(_cas, position, _encrypted ? packed + 15 & ~15 : packed);
                if (_encrypted)
                {
                    using var aes = Aes.Create();
                    aes.Key = AesKey;
                    data = aes.DecryptEcb(data, PaddingMode.None);
                }
                if (b[11] == 0) data.AsSpan(0, size).CopyTo(result.AsSpan(done));
                else OodleDecompressor.Decompress(data[..packed], result, done, size);
                done += size;
            }
            return result;
        }

        private static byte[] At(FileStream file, long position, int count)
        {
            var data = new byte[count];
            file.Position = position;
            file.ReadExactly(data);
            return data;
        }

        public void Dispose()
        {
            _toc.Dispose();
            _cas.Dispose();
        }
    }

    [GeneratedRegex(@"^Patch_
.*?(\d+)_P\.", RegexOptions.IgnoreCase)]
    private static partial Regex PatchName();
}
