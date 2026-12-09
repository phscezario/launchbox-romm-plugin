# Folder Games (`_launchbox.json`)

Per-game LaunchBox integration for folder-based ROMs. The plugin reads
`_launchbox.json` from the extracted game folder during install
(`RommProcessInstallUninstallService.ConfigureLaunchBoxGame`). Installing
DLC content itself is the emulator's job; the plugin only wires how
entries launch. On uninstall, DLC entries are removed along with the
config-listed ones, even after the `_DLCs` folder is gone.

## `_launchbox.json` is mandatory for folder games

The plugin only extracts and configures a downloaded game when the downloaded
content contains `_launchbox.json`:

- **With config** (`FolderGame`): the archive is extracted with 7-Zip (bundled
  with LaunchBox at `ThirdParty\7-Zip\7z.exe`; .NET `ZipFile` cannot read the
  Zip64 streaming archives RomM produces for large folders). The folder that
  contains the config is published as the install path and the LaunchBox entry is
  configured from it.
- **Without config**: the file/archive is kept exactly as downloaded and
  `ApplicationPath` points at it (`RomFile`/`RomArchive`). Nothing is flattened,
  renamed or guessed.
- **Server folder without config** (`NeedsConfig`): the install fails with the
  `NeedsLaunchboxConfig` code. Add `_launchbox.json` to the game on the server and
  retry; the plugin will not invent an executable.

Folder-ness is derived from the server's `fs_extension`/`fs_name` (no extension
= folder), never from `has_multiple_files`. RomM reports that flag as `true` for
ordinary single-zip games (PS1, Saturn, arcade), which older plugin versions
mistook for folder games and unzipped.

Corrupt versus incomplete archives are distinct: a truncated download is
`CorruptArchive` (bounded re-download), while a valid archive whose contents are
incomplete (for example a server-side truncated Zip64 stream) is
`ArchiveIncomplete` and is **not** re-downloaded automatically.

## Fields

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `DefaultFileName` | string | — | File launched by default, relative to the game folder (e.g. `shortcuts/Game.lnk`). **Empty means the folder itself is the game reference**: `ApplicationPath` points at the folder (e.g. PS3 disc folders booted in place by an emulator wrapper). |
| `HasDLC` | bool | `false` | `true` = every file under `_DLCs/` becomes an additional application (`DLC 1`, `DLC 2`, …). |
| `DlcUseEmulator` | bool | `false` | When `true`, `_DLCs` entries and config `AdditionalApplications` launch through the game's emulator (`UseEmulator` + `EmulatorId` + `WaitForExit`) instead of running files directly. The emulator (or its wrapper) owns DLC installation — e.g. PS3 `.pkg` files, which RPCS3 refuses to install in `--no-gui` mode, so clicking an entry boots the game and the wrapper installs everything at once. Pre/post loaders always launch directly. |
| `AdditionalApplications` | list | `[]` | `{ "Name", "Path" (relative to folder), "CommandLine" }` — game content entries. |
| `PreLoaders` / `PosLoaders` | list | `[]` | Same schema plus `WaitForExit`, `FromLaunchBoxRoot`. Run before/after the game; never routed via emulator. |

## PS3 example

```json
{
    "DefaultFileName": "",
    "HasDLC": true,
    "DlcUseEmulator": true,
    "AdditionalApplications": []
}
```

With `DlcUseEmulator: true`, clicking any entry falls through to the emulator
(or its wrapper), which resolves the file to the game root — the
`Cannot perform installation in no-gui mode!` dialog can no longer trigger.
Entries created direct by older versions are aligned to the routed form on
the next install/sync. On uninstall, DLC entries are removed along with the
config-listed ones, even after the `_DLCs` folder is gone (this includes
manually added entries pointing under `_DLCs`). The startup repair
also creates missing records for valid installs found on disk, so a game is
never stuck showing uninstalled while its files are in place.
