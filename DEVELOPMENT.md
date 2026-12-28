# Developing Mods No Worky

The code, the command-line tool and the fix files still use the old name, ModFixer. Don't rename the fix files: the app
recognizes its own fixes by `!ModFixer`.

## Build and check

```powershell
dotnet publish src/ModFixer.App -c Release -r win-x64 -o publish
```

For Linux use `-r linux-x64`; it builds on Windows too.

Run `modfixer-cli check` after any change. It needs the game installed.

To release, run the **Release** workflow in GitHub's Actions tab and type a version. It builds, packs and publishes both.

## How it works

- The game merged many per-skin textures into shared `T_Common_*` ones. `Data/moved-textures.tsv.gz` lists what each game
  material used before and uses now.
- **Broken:** a texture the mod replaces isn't used any more, or the mod's own material asks for a deleted one.
- **Not counted:** lost textures that look the same as the game's (`TexturePreview`).
- **Optional:** barely visible changes, bumps (`_N`) or shading (`_AO`) on an unchanged model, and textures the maker forgot to pack.
- **Old files:** cooked files store a property's place in its class, not its name. When the game adds or drops a property,
  every older file of that class is misread, and some crash the game. `Data/property-layouts.tsv.gz` lists each build's
  properties, and `LayoutPatcher` rewrites the places. Values are never changed, except for a few the game dropped (`Gone`),
  such as the file names in Spine animations. Classes it can't read, such as Niagara systems, are left alone and not reported.
- **Blueprints:** a blueprint's own properties count before those of the game's class, and only its own file lists them
  (`Blueprints`). A fix keeps the mod's edits, but can't add parts the game gave the blueprint since: those only get a note.
- **Too old:** only older builds can read a file, but it can't be updated for sure. Its maker has to make it again.
- Files with their properties' names inside (most repacked mods) can't be misread. One exception counts as too old: Spine
  skeletons from before S11.5. They don't say whether they are JSON or binary, and the game now needs that.
- **A fix** is `<mod>!ModFixer_99999999_P`, a copy of the affected files. For textures only the package header is edited
  (`ZenPatcher`), so no mappings are needed.
- A fix loads above every mod, so it skips materials another mod ships. It never contains `/Environment` or camera files:
  the game treats those as cheating.

## When the game moves textures again

1. Copy the old `Paks` folder **before** updating.
2. Run `pakcli mitex Marvel/Content/Marvel/ > old.tsv` on the old paks, with their own `--usmap` and `LOCALAPPDATA` set to an
   empty folder (or the current hotfix gets mixed in). Then `> new.tsv` on the new ones.
3. `modfixer-cli build-table old.tsv new.tsv src/ModFixer.Core/Data/moved-textures.tsv.gz`
4. `modfixer-cli check`

The table only covers one step, old to new. For mods from before an earlier move, merge that table in too.

## After every game update

Mods made before it may hold old files, so the property layouts need the new build:

1. Dump a `.usmap` of the new build.
2. `modfixer-cli build-layouts src/ModFixer.Core/Data/property-layouts.tsv.gz <oldest>.usmap ... <newest>.usmap`, with all the
   builds you have. Leaving one out means mods from that build may not be recognized, or be taken for
   another build's. The table now starts at 1400244 (S0).
3. `modfixer-cli check` compares it with the game's own files and fails when it is outdated.
4. If mods show up as too old because of a dropped property that doesn't matter, add it to `Gone` in `LayoutPatcher`.

## Doodles

PNGs in `src/ModFixer.App/doodles`, named `name.1.png`, `name.2.png`, ... The frames play in turn to wobble; one is enough.
To try your own without building, put them in a `doodles` folder next to the exe.

## Oodle

Needed to read the game's files, but not ours to ship. The first scan downloads it to `%LOCALAPPDATA%\UAssetTool` and checks
its SHA-256. Offline, put `oo2core_9_win64.dll` (Linux: `liboo2corelinux64.so.9`) there or next to the exe.

## License

GPL-3.0, because of UAssetTool: share the source along with the exe.
