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
            using (var cas = File.OpenWrite(Path.Combine(folder, "Damaged_9999999_P.ucas"))) cas.SetLength(1000);
            Expect("a damaged mod doesn't stop the scan", State("Damaged_9999999_P") == ModState.Unreadable && State("Edit_9999999_P") == ModState.Fixed);
            Remove("Damaged_9999999_P");

            Remove("Edit_9999999_P");
            Remove("Edit_99999999_P");
            Expect("a fix without its mod is outdated", Scan() is { Count: 2 } orphans && orphans.All(r => r.State == ModState.Outdated));
            Fix();
            Expect("fixing that removes it", Directory.GetFiles(folder).Length == 0);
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
        void Mod(string name, (string Package, string CopyOf) content, int padding = 0)
        {
            var (id, source) = (FPackageId.FromName(content.Package), FPackageId.FromName(content.CopyOf));
            var file = "../../../Marvel/Content/" + content.Package["/Game/".Length..];
            using var writer = new IoStoreWriter(Path.Combine(folder, name + ".utoc"), EIoStoreTocVersion.PerfectHashWithOverflow, EIoContainerHeaderVersion.NoExportInfo, "../../../");
            writer.WritePackageChunk(FIoChunkId.FromPackageId(new(id), 0, EIoChunkType.ExportBundleData), file + ".uasset", [.. game.Read(source)!, .. new byte[padding]], new StoreEntry { ExportCount = 1, ExportBundleCount = 1 });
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
