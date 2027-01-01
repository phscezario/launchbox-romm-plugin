# Game Manager

The Game Manager (`RommPlugin.UI/Forms/GameManagerForm.cs`) is the dialog that tracks game downloads, installations, and uninstalls. It shows **exactly one row per game**, merging the download queue (`download-state.json`) with the installed-games registry (`installed-games.json`) via `GameManagerRow.Merge()` (`RommPlugin.Core/Models/GameManagerRow.cs`).

## Buttons

| Button | Action |
|--------|--------|
| `Retry` | Retries failed/cancelled downloads. If the local `.zip` exists but is unreadable, it is discarded and a full re-download starts instead of reprocessing corrupt bytes. Re-enqueues uninstalled games. |
| `Cancel` / `Cancel All` | Cancels active or pending downloads. |
| `Uninstall` / `Uninstall All` | Deletes the game files, clears LaunchBox metadata, and marks the record uninstalled. Leftover staging artifacts of that game are cleaned up automatically. |
| `Clear` | **Always enabled.** List-only: clears completed/failed/cancelled queue entries and purges uninstalled records. It never scans or deletes files on disk; orphan cleanup belongs to Fix Installation and Verify Installation. Terminal-blocked failures stay until Force Re-download. |
| `Verify Installation` | Per-game check/repair for the selected row(s) only: aligns installed records/layout/queue paths and LaunchBox fields/XMLs, unwraps legacy wrappers, and removes leftover artifacts explicitly tied to that game's failed/cancelled queue rows (with preview/confirmation when there is anything to free). Blocks when a selected game is actively downloading/installing/uninstalling; multiple selections are processed individually with a combined summary. |
| **Settings → Fix Installation** / **RomM: Fix Installation** | Global maintenance (single preview/confirmation): repairs wrappers, records, layout, XMLs/flags/queue paths, then removes orphan paths including failed download payloads. Single-flight and idempotent; blocked while any download/install/uninstall is active. Also available as `RommPlugin.CLI.exe --fix-installations [pluginDir] [--dry-run]`. |

## Installed-flags repair (automatic on startup and on open)

Records are reconciled with the LaunchBox-side fields (`ApplicationPath` / `Installed`) at LaunchBox startup (`RommMenuPlugin.OnEventRaised`, before auto-sync) and every time the Game Manager opens. Both call the shared `InstallFlagRepairRunner.RepairAll()` (`RommPlugin.UI/Helpers/InstallFlagRepairRunner.cs`), decided per record by `InstallFlagRepairDecider` (`RommPlugin.Core/Decisions/InstallFlagRepairDecider.cs`). Silent, no setting, never blocks startup:

- record active and files present on disk, but LaunchBox fields wrong or empty → fields are rewritten from the record (silent, logged as `[Repair]`);
- record active but files gone from disk → the game is re-queued for download using the record's own location data;
- game without an active record whose resolved path is valid → LaunchBox fields are repaired and the record is adopted;
- game without an active record whose `ApplicationPath`/`Installed` point at missing content → the stale flags are cleared (`Installed = false`, `ApplicationPath = null`), never left as a phantom install;
- game no longer in LaunchBox → logged and skipped.

Validation is layout-aware: a `FolderGame` record is valid only when the folder contains `_launchbox.json`; `RomFile`/`RomArchive` records require a non-empty file and must not still be a legacy wrapper archive. A folder without `_launchbox.json` is treated as invalid (flags cleared and re-download queued), never published as a valid install. Platform XMLs are rewritten atomically with timestamped backups and LaunchBox's in-memory data is saved so both copies agree.

The same reconciliation, optionally scoped to selected games, powers the Game Manager **Verify Installation** action and the global **Fix Installation** flow (`InstalledRepairAction.RunDetailed(gameIds)`). A re-queue is skipped (but stale flags are still cleared) when the game has a terminal server-side verdict (`ArchiveIncomplete`, `NeedsLaunchboxConfig`, `CorruptArchive`), so a defective server archive is never retried automatically.

## Orphan cleanup

Failed or partial install/uninstall attempts must never leave trash behind (stray extracted files, half-created folders, stale temp dirs). Cleanup runs in two modes, both implemented by `RommOrphanCleanupService` (`RommPlugin.Core/Services/RommOrphanCleanupService.cs`, helpers in `RommPlugin.Core/Helpers/RommArchiveHelper.cs`):

### Scoped mode (per game, automatic and silent)

Runs on **every install** (success and failure paths in `RommProcessInstallUninstallService` and `GameManagerForm.AutoInstallAsync`) and on **every uninstall** (all four uninstall flows in `GameManagerForm`). Only artifacts attributable to that game are removed:

- files copied by the failed attempt (tracked during flatten extraction),
- the sibling extract folder, but only when the attempt created it,
- that game's `.part` file,
- stale `_temp_*` staging dirs next to the game's files.

### Full mode (Fix Installation / automatic sweeps)

The Game Manager **Clear** button does **not** run a disk sweep. The conservative `CleanFull()` patterns are used by automatic sweeps and by the explicit **Fix Installation** flow (before removing failed-download leftovers):

- `_temp_<32 hex>` staging dirs under the ROMs root (strict name match, older than 15 minutes),
- `*.part` files with no matching queue entry (older than 15 minutes),
- abandoned `download-state.*.tmp` files in the plugin folder.

Game folders and ROMs without an owner are never deleted automatically.

### Automatic mode (Settings)

`RommCleanupCoordinator` runs the same conservative `CleanFull()` sweep at
three configurable points (Settings → **Cleanup**):

| Trigger | Setting | Default | Scope |
|---------|---------|---------|-------|
| After a successful install | `CleanupAfterInstall` | on | Scoped to that game: its `.part` and stale staging dirs |
| LaunchBox startup | `CleanupOnStartup` | on | Full conservative sweep, in the background |
| After a sync | `CleanupAfterSync` | on | Full conservative sweep |

Automatic sweeps are skipped while a download/install is active
(`Downloading`, `WaitingInstall`, `WaitingUninstall`), never overlap, and are
coalesced when two triggers fire close together. They never delete
`Failed`/`Cancelled` payloads — use **Fix Installation** to remove them.

### Explicit mode (Fix Installation / Verify Installation / CLI)

`RommOrphanCleanupPlanner` (`RommPlugin.Core/Services/RommOrphanCleanupPlanner.cs`) builds a plan first and only then removes. It is exposed as:

- the **RomM: Fix Installation** LaunchBox menu item and the **Fix Installation** button in Settings (repairs everything, then removes global orphans in one preview/confirmation),
- the **Verify Installation** button in the Game Manager (per selected game; only artifacts explicitly tied to that game's failed/cancelled queue row, via `BuildForGame`),
- `RommPlugin.CLI.exe --fix-installations <pluginDir> [--dry-run]`.

The legacy CLI commands `--clean-orphans` and `--repair-wrappers` remain available separately. In addition to the conservative `CleanFull()` patterns, the global planner treats files belonging to `Failed`/`Cancelled` queue rows as orphans: the row's `FilePath`, `InstalledPath` and `PartFilePath`. Active transfers (`Pending`, `Downloading`, `Paused`), rows waiting for install/uninstall, and every path referenced by an active installed-games record are protected. The per-game Verify mode never scans generic staging directories. The preview shows reason, size and path; then a confirmation is required when there is something to change/free.

Both Fix and Verify share `InstallationMaintenanceGate` (one maintenance run at a time; a second click is rejected). Fix blocks if any queue item is actively downloading/installing/uninstalling; Verify blocks only if a selected game is active. `Failed`, `Cancelled` and `Installed` rows do not block either flow.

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
are missing or invalid (for example the config is definitively invalid or points
at a missing executable). Re-downloading the same bytes cannot fix it, so it is
**not** retried automatically; it is shown as **Blocked (server)** in the Game
Manager and the unusable file is removed. Fix/re-upload the archive on the RomM
server, then use **Force Re-download** to clear the marker and retry. Sync,
startup and repair never reset a terminal verdict on their own.

Local read/extraction problems are **not** server verdicts. Archive listing,
entry reads and extraction have no default timeout, so slow machines and large
Zip64 archives are not aborted on a short timeout (if a process is truly hung,
restarting LaunchBox is acceptable). If reading `_launchbox.json` for the
fail-fast check still fails locally, the check is skipped and installation
proceeds. If 7-Zip reports a fatal extraction error (exit code 2) or the
extracted folder is missing the config even though the archive listing contained
it, the install fails with a transient `ArchiveExtractFailed` code: the
downloaded archive is kept for Retry and the row is never shown as
**Blocked (server)**.

## Ordering

The Game Manager list follows a fixed hierarchy: downloading/installing rows
(plus paused/failed/waiting-uninstall queue work) on top, then `Pending` rows,
then uninstalled games (most recently uninstalled first), then installed and
remaining games. Each alphabetical group is sorted by display name, with the game
id as the final deterministic tie-breaker.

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
