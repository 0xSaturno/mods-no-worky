# Developing Mods No Worky

The code, the command-line tool and the fix files still use the old name, ModFixer. Don't rename the fix files: the app
recognizes its own fixes by `!ModFixer`.

## Build and check

```powershell
dotnet publish src/ModFixer.App -c Release -r win-x64 -o publish
```

Run `modfixer-cli check` after any change. It needs the game installed.

To release, run the **Release** workflow in GitHub's Actions tab and type a version. It builds, zips and publishes the exe.

## How it works

- The game merged many per-skin textures into shared `T_Common_*` ones. `Data/moved-textures.tsv.gz` lists what each game
  material used before and uses now.
- **Broken:** a texture the mod replaces isn't used any more, or the mod's own material asks for a deleted one.
- **Not counted:** lost textures that look the same as the game's (`TexturePreview`).
- **Optional:** barely visible changes, bumps (`_N`) or shading (`_AO`) on an unchanged model, and textures the maker forgot to pack.
- **A fix** is `<mod>!ModFixer_99999999_P`, a copy of the affected materials pointing at the right textures. Only the package
  header is edited (`ZenPatcher`), so no mappings are needed.
- A fix loads above every mod, so it skips materials another mod ships. It never contains `/Environment` or camera files:
  the game treats those as cheating.

## When the game moves textures again

1. Copy the old `Paks` folder **before** updating.
2. Run `pakcli mitex Marvel/Content/Marvel/ > old.tsv` on the old paks, with their own `--usmap` and `LOCALAPPDATA` set to an
   empty folder (or the current hotfix gets mixed in). Then `> new.tsv` on the new ones.
3. `modfixer-cli build-table old.tsv new.tsv src/ModFixer.Core/Data/moved-textures.tsv.gz`
4. `modfixer-cli check`

The table only covers one step, old to new. For mods from before an earlier move, merge that table in too.

## Doodles

PNGs in `src/ModFixer.App/doodles`, named `name.1.png`, `name.2.png`, ... The frames play in turn to wobble; one is enough.
To try your own without building, put them in a `doodles` folder next to the exe.

## Oodle

Needed to read the game's files, but not ours to ship. The first scan downloads it to `%LOCALAPPDATA%\UAssetTool` and checks
its SHA-256. Offline, put `oo2core_9_win64.dll` there or next to the exe.

## License

GPL-3.0, because of UAssetTool: share the source along with the exe.
