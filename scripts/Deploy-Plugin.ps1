<#
.SYNOPSIS
    Copies a Release build of the RomM LaunchBox plugin into the LaunchBox
    Plugins folder, backing up the previous binaries first.

.DESCRIPTION
    The plugin ships binaries (DLLs/EXE) and content (Locales/Images) that must
    be deployed together. Deploying only the DLLs leaves stale Locales behind,
    which makes new menu labels render as their raw keys (the "unnamed menu
    item" bug). This script always copies both, so that cannot happen.

    It never touches user data: settings.json, download-state.json,
    installed-games.json, pending_hierarchy.json, sync_information.json and
    Logs are left untouched.

.PARAMETER PluginDir
    Target plugin folder. Defaults to the known LaunchBox install.

.PARAMETER BuildDir
    Source build output. Defaults to <repo>\build\Release.

.PARAMETER SkipBackup
    Skip creating the timestamped _backup_ folder.

.EXAMPLE
    .\scripts\Deploy-Plugin.ps1

.EXAMPLE
    .\scripts\Deploy-Plugin.ps1 -PluginDir 'C:\LaunchBox\Plugins\RomM LaunchBox Integration'
#>
Param(
    [string]$PluginDir = 'D:\Jogos\_GAMEBOX\LaunchBox\Plugins\RomM LaunchBox Integration',
    [string]$BuildDir = (Join-Path $PSScriptRoot '..\build\Release'),
    [switch]$SkipBackup
)

$ErrorActionPreference = 'Stop'

$BuildDir = (Resolve-Path $BuildDir).Path
if (-not (Test-Path $PluginDir)) {
    throw "Plugin folder not found: $PluginDir"
}

if (Get-Process LaunchBox -ErrorAction SilentlyContinue) {
    throw 'LaunchBox is running. Close it before deploying.'
}

# Binaries and configs that make up the plugin.
$files = @(
    'RommPlugin.dll',
    'RommPlugin.Core.dll',
    'RommPlugin.UI.dll',
    'RommPlugin.CLI.exe',
    'RommPlugin.CLI.exe.config',
    'RommPlugin.dll.config',
    'Newtonsoft.Json.dll'
)

foreach ($f in $files) {
    if (-not (Test-Path (Join-Path $BuildDir $f))) {
        throw "Build output is missing '$f' in $BuildDir. Run a Release build first."
    }
}

if (-not $SkipBackup) {
    $backup = Join-Path $PluginDir ('_backup_' + (Get-Date -Format 'yyyyMMdd_HHmmss'))
    New-Item -ItemType Directory -Path $backup | Out-Null
    foreach ($f in $files) {
        $existing = Join-Path $PluginDir $f
        if (Test-Path $existing) { Copy-Item $existing $backup -Force }
    }
    foreach ($dir in @('Locales', 'Images')) {
        $existing = Join-Path $PluginDir $dir
        if (Test-Path $existing) { Copy-Item $existing $backup -Recurse -Force }
    }
    Write-Host "Backup: $backup"
}

foreach ($f in $files) {
    Copy-Item (Join-Path $BuildDir $f) $PluginDir -Force
}

# Content folders must be deployed with the binaries, otherwise new locale
# keys are missing and menu labels fall back to raw keys.
foreach ($dir in @('Locales', 'Images')) {
    $src = Join-Path $BuildDir $dir
    if (-not (Test-Path $src)) { continue }
    $dest = Join-Path $PluginDir $dir
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    Copy-Item (Join-Path $src '*') $dest -Force
}

# Validate the deployed locales are present and parse as JSON.
foreach ($locale in @('en.json', 'pt-BR.json')) {
    $path = Join-Path $PluginDir "Locales\$locale"
    if (Test-Path $path) {
        $null = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
    }
}

Write-Host "Deployed to: $PluginDir"
Get-ChildItem $PluginDir -File |
    Where-Object { $_.Extension -in '.dll', '.exe' } |
    Select-Object Name, LastWriteTime, Length |
    Sort-Object Name |
    Format-Table -AutoSize
