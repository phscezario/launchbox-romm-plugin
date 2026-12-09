# Game Manager

The Game Manager (`RommPlugin.UI/Forms/GameManagerForm.cs`) is the dialog that tracks game downloads, installations, and uninstalls. It shows **exactly one row per game**, merging the download queue (`download-state.json`) with the installed-games registry (`installed-games.json`) via `GameManagerRow.Merge()` (`RommPlugin.Core/Models/GameManagerRow.cs`).

## Buttons

| Button | Action |
|--------|--------|
| `Retry` | Retries failed/cancelled downloads. If the local `.zip` exists but is unreadable, it is discarded and a full re-download starts instead of reprocessing corrupt bytes. Re-enqueues uninstalled games. |
| `Cancel` / `Cancel All` | Cancels active or pending downloads. |
| `Uninstall` / `Uninstall All` | Deletes the game files, clears LaunchBox metadata, and marks the record uninstalled. Leftover staging artifacts of that game are cleaned up automatically. |
| `Clear` | **Always enabled.** Clears completed/failed/cancelled queue entries, purges uninstalled records, and runs the full orphan sweep (below). No confirmation dialog: it only removes plugin-owned leftovers, never user data. |
| `Clean Orphans` | Explicit orphan cleanup with preview and confirmation. Besides the conservative patterns, it removes files left by `Failed`/`Cancelled` queue rows that no active install record owns (for example a 20+ GB archive from a failed install). Also available as the **RomM: Clean Orphans** menu item and `RommPlugin.CLI.exe --clean-orphans`. |

## Installed-flags repair (automatic on startup and on open)

Records are reconciled with the LaunchBox-side fields (`ApplicationPath` / `Installed`) at LaunchBox startup (`RommMenuPlugin.OnEventRaised`, before auto-sync) and every time the Game Manager opens. Both call the shared `InstallFlagRepairRunner.RepairAll()` (`RommPlugin.UI/Helpers/InstallFlagRepairRunner.cs`), decided per record by `InstallFlagRepairDecider` (`RommPlugin.Core/Decisions/InstallFlagRepairDecider.cs`). Silent, no setting, never blocks startup:

- record active and files present on disk, but LaunchBox fields wrong or empty → fields are rewritten from the record (silent, logged as `[Repair]`);
- record active but files gone from disk → the game is re-queued for download using the record's own location data;
- game without an active record whose resolved path is valid → LaunchBox fields are repaired and the record is adopted;
- game without an active record whose `ApplicationPath`/`Installed` point at missing content → the stale flags are cleared (`Installed = false`, `ApplicationPath = null`), never left as a phantom install;
- game no longer in LaunchBox → logged and skipped.

Validation is layout-aware: a `FolderGame` record is valid only when the folder contains `_launchbox.json`; `RomFile`/`RomArchive` records require a non-empty file.

## Orphan cleanup

Failed or partial install/uninstall attempts must never leave trash behind (stray extracted files, half-created folders, stale temp dirs). Cleanup runs in two modes, both implemented by `RommOrphanCleanupService` (`RommPlugin.Core/Services/RommOrphanCleanupService.cs`, helpers in `RommPlugin.Core/Helpers/RommArchiveHelper.cs`):

### Scoped mode (per game, automatic and silent)

Runs on **every install** (success and failure paths in `RommProcessInstallUninstallService` and `GameManagerForm.AutoInstallAsync`) and on **every uninstall** (all four uninstall flows in `GameManagerForm`). Only artifacts attributable to that game are removed:

- files copied by the failed attempt (tracked during flatten extraction),
- the sibling extract folder, but only when the attempt created it,
- that game's `.part` file,
- stale `_temp_*` staging dirs next to the game's files.

### Full mode (Clear button)

`BtnClear_Click` runs `CleanFull()` after the list cleanup. Conservative on purpose — only unmistakable plugin-owned patterns:

- `_temp_<32 hex>` staging dirs under the ROMs root (strict name match, older than 15 minutes),
- `*.part` files with no matching queue entry (older than 15 minutes),
- abandoned `download-state.*.tmp` files in the plugin folder.

Game folders and ROMs without an owner are never deleted automatically.

### Explicit mode (Clean Orphans / menu / CLI)

`RommOrphanCleanupPlanner` (`RommPlugin.Core/Services/RommOrphanCleanupPlanner.cs`) builds a plan first and only then removes. It is exposed as:

- the **Clean Orphans** button in the Game Manager,
- the **RomM: Clean Orphans** LaunchBox menu item,
- `RommPlugin.CLI.exe --clean-orphans <pluginDir> [--dry-run]`.

In addition to the conservative patterns from `CleanFull()`, it treats files belonging to `Failed`/`Cancelled` queue rows as orphans: the row's `FilePath`, `InstalledPath` and `PartFilePath`. Active transfers (`Pending`, `Downloading`, `Paused`), rows waiting for install/uninstall, and every path referenced by an active installed-games record are protected. The preview shows reason, size and path; then a confirmation is required.

### Safety rules (all modes)

- Everything is contained under the ROMs root (`RommArchiveHelper.IsUnderRoot`) — cleanup can never escape it.
- A file that belongs to another game or to an active install record (`InstalledPath`/`FilePath`) is never touched.
- `--dry-run` only lists (`Planned`) and never deletes.
- Every pass logs what it removed (`[Cleanup] ... removed N leftover(s): ...`).

## Corrupt vs incomplete archives

A truncated download produces a zip whose listing cannot be read. Reprocessing
the same bytes can never succeed, so:

1. The integrity gate (`DownloadArchiveDecider` → `ArchiveTool.Probe`) rejects the
   file **before** it reaches the install pass. Probing prefers LaunchBox's 7-Zip,
   because .NET `ZipFile` cannot open the Zip64 streaming archives RomM produces
   for large folder games; a 22 GB folder game is no longer mistaken for corrupt.
2. The counter (`CorruptArchiveAttempts`, persisted) is incremented at this gate
   and capped by `MaxCorruptArchiveRedownloads` (`3`). Below the cap the item goes
   back to `Pending` with a backoff (`NextRetryAt`); after the cap it becomes
   `Failed` so the queue cannot loop forever.
3. Manual retries follow the same rule (`GameManagerForm.RetrySmart`): an
   unreadable local `.zip` is discarded and re-downloaded instead of reprocessed.

`ArchiveIncomplete` is different: the archive is readable/valid but its contents
are missing or invalid (for example a server-side truncated Zip64 stream where
`_launchbox.json` is unreadable, or the config points at a missing executable).
Re-downloading the same bytes cannot fix it, so it is **not** retried
automatically; the unusable file is removed and the task waits for a manual Retry.

Failures are logged as `ERROR` with game id, phase, code and path, e.g.
`[Download] Game 1110 '...' phase=integrity code=CorruptArchive path='...'`.

## Atomic extraction

- Folder games (`ArchiveTool.TryExtractGameFolder`) extract with 7-Zip into a
  `<target>._tmp_<guid>` staging dir, locate the shallowest `_launchbox.json`,
  and publish only that game folder with an atomic `Directory.Move`.
- Only archives containing `_launchbox.json` are extracted. Everything else is
  kept as downloaded and `ApplicationPath` points at the file (`RomFile`) or zip
  (`RomArchive`); `UnzipAndFlatten` no longer exists.
- Zip deletion retries a few times to survive transient antivirus/Explorer locks.

## Related files

| File | Purpose |
|------|---------|
| `download-state.json` | Queue state (statuses: `Pending`, `Downloading`, `WaitingInstall`, `Installed`, `Failed`, `Cancelled`, `Completed`, `WaitingUninstall`) |
| `installed-games.json` | Installed-games registry (source of truth for the installed list) |
| `CorruptArchiveAttempts` | Per-item counter of corrupt-archive re-downloads (incremented at the integrity gate, reset on fresh enqueue) |
| `RetryCount` / `NextRetryAt` | Transient retry counter and scheduled backoff timestamp (persisted) |
| `ErrorCode` | Stable machine-readable failure code (see [Architecture](architecture.md#downloadinstall-error-codes)) |
| `InstalledPath` / `Layout` | Resolved install path and layout (`FolderGame`, `RomArchive`, `RomFile`, `NeedsConfig`), persisted on the queue item and the installed record |
