# Architecture

This document describes the system architecture, project structure, and design patterns used in the LaunchBox RomM Plugin.

## Solution Structure

```
LaunchBoxRommPlugin.slnx
│
├── RommPlugin/                  # Main plugin DLL (net48)
│   ├── RommPlugin.cs            # Entry point: RommMenuPlugin class
│   ├── ApiClient/               # HTTP client for RomM REST API
│   ├── Helpers/                 # Game helpers, metadata comparison
│   ├── MenuItems/               # LaunchBox menu item implementations
│   │   └── Buttons/             # Concrete menu items (Sync, Settings, etc.)
│   └── Services/                # Sync engine, metadata mapping, images, stats
│
├── RommPlugin.Core/             # Shared core library (net48)
│   ├── Constants/               # All constants (prefixes, filenames, limits)
│   ├── Helpers/                 # Auth, file writing, credential storage, archive helpers
│   ├── Interfaces/              # IProgressReporter
│   ├── Locale/                  # i18n locale manager
│   ├── Locales/                 # JSON locale files (en, pt-BR)
│   ├── Logging/                 # File-based logger with auto-cleanup
│   ├── Models/                  # All data models (21 files)
│   │   └── Statics/             # Static constants (custom fields, extensions)
│   ├── Services/                # Download queue, installed games, updates, orphan cleanup
│   └── Storage/                 # Settings, paths, sync state persistence
│
├── RommPlugin.UI/               # Windows Forms UI library (net48)
│   ├── Forms/                   # Settings, Platform Selector, Game Manager, etc.
│   ├── Helpers/                 # Icon, progress rendering, file watcher
│   └── Reporters/               # IProgressReporter implementation for UI
│
├── RommPlugin.CLI/              # Console tool (net48, Exe)
│   └── Program.cs               # Parents.xml hierarchy fix, remove-all cleanup
│
├── RommPlugin.Tests/            # Unit tests (net48)
│   ├── Helpers/                 # Auth, game helpers, file writer, credential tests
│   ├── Models/                  # Settings, stats, screenshot, download tests
│   └── Services/                # API client, metadata mapper, sync stats tests
│
├── lib/LaunchBox/               # LaunchBox plugin SDK (vendored DLL)
├── Images/                      # Plugin icons (ico.ico, ico.png)
├── .github/workflows/           # CI/CD pipelines (5 workflows)
├── Directory.Build.props        # Shared MSBuild properties
├── VERSION                      # Current version: 1.0.3
└── settings.example.json        # Template settings file
```

## Dependency Graph

```
RommPlugin (main DLL)
  ├── depends on → RommPlugin.Core
  ├── depends on → RommPlugin.UI
  └── references → Unbroken.LaunchBox.Plugins.dll (vendored)

RommPlugin.UI
  └── depends on → RommPlugin.Core

RommPlugin.CLI
  └── depends on → RommPlugin.Core

RommPlugin.Tests
  ├── depends on → RommPlugin
  ├── depends on → RommPlugin.UI
  └── depends on → RommPlugin.Core
```

All projects target **.NET Framework 4.8** (`net48`).

## Entry Point

The plugin is loaded by LaunchBox via the `RommMenuPlugin` class in `RommPlugin/RommPlugin.cs`. This class implements:

- **`ISystemEventsPlugin`** - Receives system events (startup, shutdown)
- **`IGameLaunchingPlugin`** - Receives game launch/exit events

### Startup Flow

```
LaunchBox startup
  └─→ RommMenuPlugin.OnEventRaised("LaunchBoxStartupCompleted")
       ├── Load settings from settings.json
       ├── Initialize logger
       ├── Initialize DI container (ServiceLocator.Initialize)
       ├── Initialize locale system
       ├── Check for pending updates (GitHub)
       ├── Process pending install/uninstall events
       └── Auto-sync (if interval criteria met)
```

### Sync Flow

```
User clicks "RomM: Sync" (or auto-sync)
  └─→ RommSyncService.SyncAsync()
       ├── Connect to RomM server
       ├── Fetch platforms → PlatformSelectorForm
       ├── For each platform:
       │   ├── Fetch games (paginated, 1000 per page)
       │   ├── Hash-based comparison (skip unchanged)
       │   ├── Pull/push metadata (admin mode)
       │   ├── Download cover art (if missing)
       │   ├── Sync screenshots (bidirectional)
       │   └── Sync play stats (bidirectional)
       ├── Update LaunchBox platform XML files
       ├── Invoke CLI for Parents.xml hierarchy fix
       └── Save resume state
```

## Design Patterns

### Dependency Injection

The project uses `Microsoft.Extensions.DependencyInjection` wrapped in a static `ServiceLocator` class (`RommPlugin.Core/ServiceLocator.cs`).

```csharp
// Initialization (in RommPlugin.cs)
ServiceLocator.Initialize(services =>
{
    services.AddSingleton<IRommApiClient>(apiClient);
    services.AddSingleton<IRommSyncService, RommSyncService>();
    services.AddSingleton<IRommImageService, RommImageService>();
    // ... more registrations
});

// Usage
var syncService = ServiceLocator.GetService<IRommSyncService>();
```

### Interface-Based Design

All major services have interface + implementation pairs:

| Interface | Implementation | Purpose |
|-----------|---------------|---------|
| `IRommApiClient` | `RommApiClient` | HTTP client for RomM API |
| `IRommSyncService` | `RommSyncService` | Core sync engine |
| `IRommImageService` | `RommImageService` | Cover art download |
| `IRommMetadataMapper` | `RommMetadataMapper` | RomM → LaunchBox field mapping |
| `IRommScreenshotSync` | `RommScreenshotSync` | Bidirectional screenshot sync |
| `IRommStatsService` | `RommStatsService` | Play count/time sync |
| `IRommBackupService` | `RommBackupService` | XML backup management |
| `IRommHierarchyCli` | `RommHierarchyCli` | Parents.xml manipulation |
| `IRommResetServerService` | `RommResetServerService` | Delete server metadata |
| `IDownloadQueueService` | `DownloadQueueService` | Download queue management |
| `IInstalledGamesService` | `InstalledGamesService` | Installed games tracking |

Static (no interface) core services: `RommOrphanCleanupService` (scoped/conservative sweeps), `RommOrphanCleanupPlanner` (explicit cleanup with dry-run), `RommCleanupCoordinator` (install/startup/sync triggers, busy gate and coalescing), `RetryPolicy` (transient/permanent classification and backoff), `GameLayoutDecider` (folder vs file/archive vs needs-config) and `RommArchiveHelper`/`ArchiveTool` (archive probing/extraction with a 7-Zip backend and lock-tolerant deletion).

### Hash-Based Sync Optimization

Each game's remote metadata is hashed. During sync, if the hash hasn't changed since the last sync, the game is skipped entirely (zero API calls). This reduces API calls from ~24,000 to ~51 for a library of 8,000 games with 50 changes.

### Atomic File Writes

The `SafeFileWriter` helper (`RommPlugin.Core/Helpers/SafeFileWriter.cs`) ensures data integrity by:
1. Writing to a temporary file
2. Copying the temp file to the target location
3. Deleting the temp file

This prevents data corruption if the process crashes mid-write.

### Credential Encryption

Passwords and API tokens are encrypted at rest using Windows DPAPI via `SecureCredentialStorage` (`RommPlugin.Core/Helpers/SecureCredentialStorage.cs`). The encryption is machine-specific and user-specific.

## Key Data Files

| File | Purpose | Managed By |
|------|---------|-----------|
| `settings.json` | Plugin configuration (URL, credentials, behavior) | User / SettingsForm |
| `sync_information.json` | Sync resume state (completed platforms/games) | RommSyncService |
| `installed-games.json` | Persistent install state | InstalledGamesService |
| `download-state.json` | Download queue state (resume after restart) | DownloadQueueService |
| `download-state.*.tmp` / `_temp_*` / `*.part` | Transient extraction/download artifacts, removed by the orphan sweep | RommOrphanCleanupService |
| `pending_hierarchy.json` | Pending Parents.xml fixes | RommHierarchyCli |

## Download/install error codes

`DownloadItem.ErrorCode` is persisted in `download-state.json` and is stable across versions:

| Code | Meaning | Automatic handling |
|------|---------|--------------------|
| `Http5xx` / `Http408` / `Http429` | Transient server failure | Retried with exponential backoff + jitter; `Retry-After` honoured |
| `Http4xx` (e.g. `Http404`, `Http403`) | Permanent failure | No automatic retry |
| `Timeout` / `Stall` / `HttpRequest` / `Io` | Transient transfer failure | Retried; `.part` kept for resume |
| `CorruptArchive` | Download is unreadable/truncated | Bounded re-download (`MaxCorruptArchiveRedownloads`) |
| `ArchiveIncomplete` | Archive is valid but its contents are incomplete/invalid (server side) | No automatic re-download; delete the unusable file and retry manually |
| `NeedsLaunchboxConfig` | Server folder game without `_launchbox.json` | No automatic retry; add the config on the server |
| `MissingCustomFields` / `FileNotFound` / `InstallFailed` | Install prerequisites failed | No automatic retry |

`DownloadItem.NextRetryAt` records the scheduled retry; `RetryCount` and
`CorruptArchiveAttempts` are persisted so a restart cannot reset the caps.
Every failure is logged as `ERROR` with game id, phase, code and path.

## Image Types

| Constant | Value | Usage |
|----------|-------|-------|
| `ImageTypeBoxFront` | `"Box - Front"` | Primary cover art |
| `ImageTypeFanartBoxFront` | `"Fanart - Box - Front"` | Fan art variant |
| `ImageTypeAdvertisementFlyerFront` | `"Advertisement Flyer - Front"` | Promotional art |
| `ImageTypeScreenshot` | `"Screenshot"` | Game screenshots |

## CLI Tool

`RommPlugin.CLI.exe` is a separate console application invoked by the main plugin for operations that require process isolation:

1. **Parents.xml hierarchy fix** - Manipulates LaunchBox's `Parents.xml` to set correct parent categories for RomM platforms (the LaunchBox API doesn't support this programmatically)
2. **Legacy installed playlist cleanup** - Deletes the `RomM _ * Installed.xml` / `RomM _ Installed Games.xml` playlists generated by older plugin versions and their links in `Parents.xml`. Playlists are no longer created; this only removes leftovers (`LegacyPlaylistDecider`)
3. **Remove all RomM data** - Cleanup command to remove all synchronized data from LaunchBox
5. **Installation maintenance** - `--repair-wrappers` unwraps legacy wrapper archives and aligns records/XML/state; `--fix-installations` runs the unified repair + orphan cleanup flow; `--clean-orphans` keeps the standalone explicit cleanup. All accept `--dry-run`.

```bash
# Fix hierarchy
RommPlugin.CLI.exe pending_hierarchy.json

# Remove all RomM data
RommPlugin.CLI.exe --remove-all "C:\LaunchBox\Data" [--restart]

# Fix installations (repair wrappers/records/XMLs/flags/state, then remove orphans)
RommPlugin.CLI.exe --fix-installations "C:\LaunchBox\Plugins\RomM LaunchBox Integration" --dry-run
RommPlugin.CLI.exe --fix-installations "C:\LaunchBox\Plugins\RomM LaunchBox Integration"

# Standalone wrappers repair or orphan cleanup
RommPlugin.CLI.exe --repair-wrappers "C:\LaunchBox\Plugins\RomM LaunchBox Integration" [--dry-run]
RommPlugin.CLI.exe --clean-orphans "C:\LaunchBox\Plugins\RomM LaunchBox Integration" [--dry-run]
```

The unified flow is exposed as **RomM: Fix Installation** in the LaunchBox menu
and **Fix Installation** in Settings; both show one preview and ask for
confirmation. The Game Manager **Verify Installation** button is the per-game
counterpart (only the selected game(s), including artifacts explicitly tied to
their failed/cancelled queue rows).

## Key Constants

Defined in `RommPlugin.Core/Constants/RommConstants.cs`:

| Constant | Value | Description |
|----------|-------|-------------|
| `PlatformPrefix` | `"RomM \| "` | Prefix for RomM platform names |
| `RootCategoryName` | `"RomM"` | Root category in LaunchBox hierarchy |
| `MaxConcurrentDownloads` | `5` | Max simultaneous downloads |
| `ApiPageSize` | `1000` | Games per API page |
| `MaxRetryAttempts` | `5` | Download retry limit |
| `MaxCorruptArchiveRedownloads` | `3` | Auto re-downloads for corrupt archives before giving up |
| `CorruptArchiveMarker` | `"CorruptArchive"` | `DownloadItem.Error` marker for unreadable zips |
| `ArchiveIncompleteMarker` | `"ArchiveIncomplete"` | Valid archive with incomplete/invalid contents (not auto re-downloaded) |
| `NeedsConfigMarker` | `"NeedsLaunchboxConfig"` | Server folder game without `_launchbox.json` |
| `HttpTimeoutSeconds` | `120` | HTTP request timeout |
| `UploadTimeoutSeconds` | `300` | Upload timeout |
| `MaxXmlBackups` | `5` | Max XML backup files |
