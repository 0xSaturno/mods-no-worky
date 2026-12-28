using ModFixer.Core;
using UAssetTool.IoStore;
using FPackageId = UAssetTool.ZenPackage.FPackageId;

/// <summary>Scans and fixes small made-up mods in a temp folder: which mods count as broken, and what a fix may touch.</summary>
internal static class RuleCheck
{
    public static void Run(GamePaks game)
    {
        var table = TextureTable.LoadBuiltIn();
        var folder = Directory.CreateTempSubdirectory("ModFixerCheck_").FullName;
        try
        {
            // A color texture the game moved, used by several materials, and another one that looks different.
            var moved = table.Uses.GroupBy(u => u.Old).First(g => g.Key.EndsWith("_D") && g.Count() > 1 && g.Select(u => u.New).Distinct().Count() == 1
                && g.All(u => !u.Ambiguous && ModRepairer.IsAllowed(u.Material) && Uses(u.Material, u.New)) && Look(g.First().New) is not null);
            var (lost, current, materials) = (moved.Key, moved.First().New, moved.Select(u => u.Material).Distinct().ToList());
            var other = table.Uses.Select(u => u.New).Distinct().First(t => t.EndsWith("_D") && Look(t)?.DifferenceFrom(Look(current)!) > 50);

            Mod("Copy_9999999_P", (lost, current));
            Expect("an unedited copy is fine", State("Copy_9999999_P") == ModState.Fine);
            Remove("Copy_9999999_P");

            Mod("Edit_9999999_P", (lost, other));
            Expect("a lost edit is broken", State("Edit_9999999_P") == ModState.Broken);
            Fix();
            Expect("fixing it works", State("Edit_9999999_P") == ModState.Fixed && FixedMaterials() == materials.Count);

            Mod("Other_9999999_P", (materials[0], materials[0]));
            Expect("a fix that overrides another mod is outdated", State("Edit_9999999_P") == ModState.Outdated && State("Other_9999999_P") == ModState.Fine);
            Fix();
            Expect("a rebuilt fix leaves the other mod alone", State("Edit_9999999_P") == ModState.Fixed && FixedMaterials() == materials.Count - 1);
            Remove("Other_9999999_P");
            Fix();

            Mod("Edit_99999999_P", (lost, other));
            Fix();
            Expect("mods that differ in their number have a fix each", State("Edit_9999999_P") == ModState.Fixed && State("Edit_99999999_P") == ModState.Fixed && ModRepairer.FindFixes(folder).Count == 2);

            Mod("Damaged_9999999_P", (lost, other), padding: 5 << 20); // big packages are only read when textures are compared
            long rest;
            using (var reader = new IoStoreReader(Path.Combine(folder, "Damaged_9999999_P.utoc"))) rest = (long) reader.Toc.CompressionBlocks[1].Offset;
            using (var cas = File.OpenWrite(Path.Combine(folder, "Damaged_9999999_P.ucas"))) cas.SetLength(rest); // its header is still whole
            Expect("a damaged mod doesn't stop the scan", State("Damaged_9999999_P") == ModState.Unreadable && State("Edit_9999999_P") == ModState.Fixed);
            Remove("Damaged_9999999_P");

            Remove("Edit_9999999_P");
            Remove("Edit_99999999_P");
            Expect("a fix without its mod is outdated", Scan() is { Count: 2 } orphans && orphans.All(r => r.State == ModState.Outdated));
            Fix();
            Expect("fixing that removes it", Directory.GetFiles(folder).Length == 0);

            // The game crashed on an old copy of this mesh in a real mod.
            const string mesh = "/Game/Marvel/VFX/Meshes/Characters/1030/SM_1030001_EnergySand_1_002";
            var now = game.Read(FPackageId.FromName(mesh))!;
            var layouts = PropertyLayouts.BuiltIn;
            Mod("Old_9999999_P", (mesh, mesh), change: data => LayoutPatcher.Convert(data, ZenPatcher.ReadHeader(data), layouts, layouts.Current, 24, game.Read));
            Expect("a file from an older game is broken", State("Old_9999999_P") == ModState.Broken);
            Fix();
            Expect("fixing it gives the game's own file back", State("Old_9999999_P") == ModState.Fixed && Fixed(mesh).AsSpan().SequenceEqual(now));
            Remove("Old_9999999_P");
            Fix();

            // The same kind of file under a name of the mod's own, so the game's can't tell which version it is from.
            const string material = "/Game/Marvel/Characters/1028/1028503/Materials/Lobby/MI_1028503_ShowRimLight_HeroDetails";
            Mod("Own_9999999_P", ("/Game/Marvel/ModFixerCheck/MI_Own", material), change: data => LayoutPatcher.Convert(data, ZenPatcher.ReadHeader(data), layouts, layouts.Current, 37, game.Read));
            Expect("an old file that can't be updated isn't called fine", Scan().Single() is { State: ModState.TooOld, Notes.Count: > 0, OldFiles.Count: 0 });
            Remove("Own_9999999_P");

            // A pendant's animation from before the game dropped the file names in it. Some mods crashed on those too.
            const string pendant = "/Game/Marvel/UI/SpineAnimation/Pendant/3810350001/SP_Pendant_3810350001_VX", json = "/Game/Marvel/UI/SpineAnimation/Pendant/3810410001/SP_Pendant_3810410001_VX";
            foreach (var (asset, isAtlas) in new[] { (pendant + "_Atlas", true), (pendant, false), (json, false) })
            {
                var animation = game.Read(FPackageId.FromName(asset))!;
                // The first name in it is the one WithFileName uses, and its ending says which format the skeleton is in.
                if (asset == json) ".json"u8.CopyTo(animation.AsSpan(animation.AsSpan().IndexOf("SP_Pendant_3810410001_VX"u8) + "SP_Pendant_3810410001_VX".Length - 5));
                Mod("Old_9999999_P", (asset, asset), change: _ => WithFileName(animation, isAtlas));
                Expect("an animation with a file name is broken", State("Old_9999999_P") == ModState.Broken);
                Fix();
                Expect("fixing it gives the game's own animation back", State("Old_9999999_P") == ModState.Fixed && Fixed(asset).AsSpan().SequenceEqual(animation));
                Remove("Old_9999999_P");
                Fix();
            }

            // An edited blueprint made from another one. Its own object lists what the blueprints add before what the game's class has, which got one more in 4265000.
            const string blueprint = "/Game/Marvel/Characters/1011/1011100/1011100_ChildBP";
            var edited = game.Read(FPackageId.FromName(blueprint))!;
            edited.AsSpan(DefaultObject(edited) + 8, 4).Clear(); // it asks for nothing now, where the game's asks for one of its parts
            Mod("Old_9999999_P", (blueprint, blueprint), change: _ => LayoutPatcher.Convert(edited, ZenPatcher.ReadHeader(edited), layouts, layouts.Current, 43, game.Read));
            Expect("a blueprint from an older game is broken", State("Old_9999999_P") == ModState.Broken);
            Fix();
            Expect("fixing it keeps the mod's edit", State("Old_9999999_P") == ModState.Fixed && Fixed(blueprint).AsSpan().SequenceEqual(edited));
            Remove("Old_9999999_P");
            Fix();

            Mod("Behind_9999999_P", (blueprint, blueprint), change: WithoutPart);
            Expect("a blueprint without a part the game's has gets a note", Scan().Single() is { State: ModState.Fine, Notes.Count: 1 });
            Remove("Behind_9999999_P");

            const string emote = "/Game/Marvel/Characters/1015/1015001/Animations/Emotes/Emote_10153002060";
            Mod("Tool_9999999_P", (emote, emote), change: WithLongList);
            Expect("a list of properties written by another tool isn't old", Scan().Single() is { State: ModState.Fine, Notes.Count: 0 });
            Remove("Tool_9999999_P");

            // Without a file name either, nothing says which format it is in. In a file with its properties' names, the game skips the file name.
            foreach (var hasNames in new[] { false, true })
            {
                Mod("Old_9999999_P", (pendant, pendant), change: data => WithoutFormat(data, hasNames));
                Expect("an animation without a format isn't called fine", Scan().Single() is { State: ModState.TooOld, Notes.Count: > 0, OldFiles.Count: 0 });
                Remove("Old_9999999_P");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        bool Uses(string material, string texture) =>
            game.Read(FPackageId.FromName(material)) is { } data && ZenPatcher.ImportedNames(ZenPatcher.ReadHeader(data)).Contains(texture, StringComparer.OrdinalIgnoreCase);

        TexturePreview? Look(string texture) => game.Read(FPackageId.FromName(texture)) is { } data ? TexturePreview.Read(data, () => game.ReadBulk(FPackageId.FromName(texture))) : null;

        IReadOnlyList<ModReport> Scan() => ModScanner.Scan(folder, game, table);

        ModState State(string mod) => Scan().Single(r => r.Name == mod).State;

        // The name stood last: an atlas has nothing there now, a skeleton one byte for its format.
        static byte[] WithFileName(byte[] data, bool isAtlas)
        {
            var header = ZenPatcher.ReadHeader(data);
            var cut = isAtlas ? 0 : 1;
            byte[] old = [.. data[..^(8 + cut)], .. new byte[8], .. data[^8..]];
            if (isAtlas) old[(int) header.Summary.HeaderSize + 1] = 0x07; // three properties instead of two
            BitConverter.TryWriteBytes(old.AsSpan(header.Summary.ExportMapOffset + 8), (long) header.ExportMap[0].CookedSerialSize + 8 - cut);
            return old;
        }

        static int DefaultObject(byte[] data) =>
            ZenPatcher.ReadHeader(data) is var header ? (int) header.Summary.HeaderSize + (int) header.ExportMap.First(e => (e.ObjectFlags & 0x10) != 0).CookedSerialOffset : 0;

        // Gives an object another name, so the game's has one more.
        static byte[] WithoutPart(byte[] data)
        {
            BitConverter.TryWriteBytes(data.AsSpan(ZenPatcher.ReadHeader(data).Summary.ExportMapOffset + 20), 12345); // the number behind its name
            return data;
        }

        // The first three properties one by one, instead of in one piece.
        static byte[] WithLongList(byte[] data)
        {
            var header = ZenPatcher.ReadHeader(data);
            var start = (int) header.Summary.HeaderSize;
            if (BitConverter.ToUInt16(data, start) != 3 << 9) throw new Exception("FAIL the emote changed, so this needs another one");
            byte[] longer = [.. data[..start], 0, 2, 0, 2, 0, 2, .. data[(start + 2)..]];
            BitConverter.TryWriteBytes(longer.AsSpan(header.Summary.ExportMapOffset + 8), (long) header.ExportMap[0].CookedSerialSize + 4);
            return longer;
        }

        static byte[] WithoutFormat(byte[] data, bool hasNames)
        {
            var header = ZenPatcher.ReadHeader(data);
            if (hasNames) // the scan only looks at this flag and the list of names
            {
                data[17] &= 0xDF; // PackageFlags, PKG_UnversionedProperties
                return data;
            }
            byte[] old = [.. data[..^9], .. data[^8..]];
            old[(int) header.Summary.HeaderSize + 1] = 0x03; // one property instead of two
            BitConverter.TryWriteBytes(old.AsSpan(header.Summary.ExportMapOffset + 8), (long) header.ExportMap[0].CookedSerialSize - 1);
            return old;
        }

        byte[] Fixed(string package)
        {
            using var reader = new IoStoreReader(ModRepairer.FindFixes(folder).Single());
            return reader.ReadChunk(FIoChunkId.FromPackageId(new(FPackageId.FromName(package)), 0, EIoChunkType.ExportBundleData));
        }

        int FixedMaterials()
        {
            using var reader = new IoStoreReader(ModRepairer.FindFixes(folder).Single());
            return reader.Toc.Chunks.Count(c => c.GetChunkType() == EIoChunkType.ExportBundleData);
        }

        void Fix()
        {
            var reports = Scan();
            foreach (var mod in reports.Where(r => r.State is ModState.Broken or ModState.Outdated)) ModRepairer.Repair(mod, reports, game);
        }

        // A mod that replaces a package with a copy of one of the game's.
        void Mod(string name, (string Package, string CopyOf) content, int padding = 0, Func<byte[], byte[]>? change = null)
        {
            var (id, source) = (FPackageId.FromName(content.Package), FPackageId.FromName(content.CopyOf));
            var file = "../../../Marvel/Content/" + content.Package["/Game/".Length..];
            var data = change is null ? game.Read(source)! : change(game.Read(source)!);
            using var writer = new IoStoreWriter(Path.Combine(folder, name + ".utoc"), EIoStoreTocVersion.PerfectHashWithOverflow, EIoContainerHeaderVersion.NoExportInfo, "../../../");
            writer.WritePackageChunk(FIoChunkId.FromPackageId(new(id), 0, EIoChunkType.ExportBundleData), file + ".uasset", [.. data, .. new byte[padding]], new StoreEntry { ExportCount = 1, ExportBundleCount = 1 });
            if (game.ReadBulk(source) is { } bulk) writer.WriteChunk(FIoChunkId.FromPackageId(new(id), 0, EIoChunkType.BulkData), file + ".ubulk", bulk);
            writer.Complete();
            File.WriteAllText(Path.Combine(folder, name + ".pak"), "");
        }

        void Remove(string name)
        {
            foreach (var extension in new[] { ".utoc", ".ucas", ".pak" }) File.Delete(Path.Combine(folder, name + extension));
        }

        static void Expect(string what, bool holds)
        {
            if (!holds) throw new Exception($"FAIL {what}");
            Console.WriteLine($"ok   {what}");
        }
    }
}
