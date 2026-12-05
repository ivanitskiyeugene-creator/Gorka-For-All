[CmdletBinding()]
param(
    [string]$PaksDirectory = 'D:\Steam\steamapps\common\IntoTheRadius\IntoTheRadius\Content\Paks',
    [string]$QueueDirectory,
    [string]$MappingsFile,
    [string]$OodleLibrary
)
$ErrorActionPreference = 'Stop'
$taskName = 'Early Vibes Asset Export Bridge (ITR1)'
$oldInstall = Join-Path $env:LOCALAPPDATA 'EarlyVibes\ExportBridge'
$install = Join-Path $env:LOCALAPPDATA 'EarlyVibes\ExportBridge-ITR1'
Write-Host 'Early Vibes Export Bridge v3 - add ITR1 (leaves ITR2 as-is)'

function Test-InDirectory([string]$Path, [string]$Parent) {
    $child = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $base = [IO.Path]::GetFullPath($Parent).TrimEnd('\')
    return ($child -eq $base -or $child.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase))
}
function Assert-NotLink([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).LinkType -in @('Junction', 'SymbolicLink')) {
        throw 'Use real local paths; links and junctions are not supported for the ITR1 profile.'
    }
}

if (Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue) {
    throw 'ITR1 is already configured. Run Remove-ITR1.ps1 before configuring it again. Do not remove the ITR2 task.'
}
if (Get-Process -Name 'IntoTheRadius-Win64-Shipping' -ErrorAction SilentlyContinue) {
    throw 'Close Into the Radius 1 before setting up its export profile.'
}
$dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue
if (-not $dotnet -or -not ((& $dotnet.Source --list-sdks) -match '^10\.')) {
    throw 'The Microsoft .NET 10 SDK already used by the ITR2 bridge is required.'
}

# The supplied path points directly at steamapps/common/<install>/IntoTheRadius/Content/Paks.
$paks = Get-Item -LiteralPath ($PaksDirectory.Trim().Trim('"'))
$content = $paks.Parent
$project = $content.Parent
$game = $project.Parent
$common = $game.Parent
$steamApps = $common.Parent
if ($paks -isnot [IO.DirectoryInfo] -or $paks.Name -ne 'Paks' -or $content.Name -ne 'Content' -or
    $project.Name -ne 'IntoTheRadius' -or $common.Name -ne 'common' -or $steamApps.Name -ne 'steamapps' -or
    -not (Test-Path -LiteralPath (Join-Path $paks.FullName 'pakchunk0-WindowsNoEditor.pak') -PathType Leaf)) {
    throw 'Use -PaksDirectory with the Steam ITR1 IntoTheRadius\Content\Paks folder, not ITR2 or a mod archive.'
}
Assert-NotLink $paks.FullName
$manifest = Join-Path $steamApps.FullName 'appmanifest_1012790.acf'
if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { throw 'Steam appmanifest_1012790.acf was not found beside common.' }
Assert-NotLink $manifest
$manifestText = Get-Content -LiteralPath $manifest -Raw
$apps = [regex]::Matches($manifestText, '(?m)^[ \t]*"appid"[ \t]+"([0-9]+)"[ \t]*\r?$')
$builds = [regex]::Matches($manifestText, '(?m)^[ \t]*"buildid"[ \t]+"([1-9][0-9]{0,19})"[ \t]*\r?$')
$dirs = [regex]::Matches($manifestText, '(?m)^[ \t]*"installdir"[ \t]+"([^"/\\:]+)"[ \t]*\r?$')
if ($apps.Count -ne 1 -or $apps[0].Groups[1].Value -ne '1012790' -or $builds.Count -ne 1 -or
    $dirs.Count -ne 1 -or $dirs[0].Groups[1].Value -ne $game.Name) {
    throw 'The ITR1 Steam manifest does not match the selected installation.'
}
$buildId = $builds[0].Groups[1].Value
Write-Host "Found Steam ITR1 build $buildId."

# Read the existing bridge configuration for the queue and optional local codec; never edit it.
$legacyPath = Join-Path $oldInstall 'bridge.json'
$legacy = $null
if (Test-Path -LiteralPath $legacyPath -PathType Leaf) {
    $legacy = Get-Content -LiteralPath $legacyPath -Raw | ConvertFrom-Json
}
if (-not $QueueDirectory -and $legacy) { $QueueDirectory = [string]$legacy.queueDirectory }
if (-not $QueueDirectory) { $QueueDirectory = Read-Host 'Local path to the existing private EarlyVibes_Queue folder' }
if (-not $QueueDirectory -or -not (Test-Path -LiteralPath ($QueueDirectory.Trim().Trim('"')) -PathType Container)) {
    throw 'Select the existing synced EarlyVibes_Queue folder, not a web link.'
}
$queueRoot = (Get-Item -LiteralPath ($QueueDirectory.Trim().Trim('"'))).FullName
if ($queueRoot.TrimEnd('\') -eq [IO.Path]::GetPathRoot($queueRoot).TrimEnd('\') -or
    (Test-InDirectory $queueRoot $game.FullName) -or (Test-InDirectory $game.FullName $queueRoot) -or
    (Test-InDirectory $queueRoot $install) -or (Test-InDirectory $install $queueRoot) -or
    (Test-InDirectory $queueRoot $oldInstall) -or (Test-InDirectory $oldInstall $queueRoot) -or
    (Test-InDirectory $PSScriptRoot $queueRoot) -or (Test-InDirectory $PSScriptRoot $game.FullName) -or
    (Test-InDirectory $install $game.FullName)) {
    throw 'Use a dedicated queue folder. Extract this update outside Drive and Steam.'
}
$queue = Join-Path $queueRoot 'itr1'
$inbox = Join-Path $queue 'inbox'
$outbox = Join-Path $queue 'outbox'
foreach ($path in @($queue, $inbox, $outbox, $install)) {
    if (Test-Path -LiteralPath $path) {
        if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "Expected a directory: $path" }
        Assert-NotLink $path
    }
}

$bundledMapping = -not $MappingsFile
if ($bundledMapping) { $MappingsFile = Join-Path $PSScriptRoot 'Mappings.usmap' }
if (-not (Test-Path -LiteralPath $MappingsFile -PathType Leaf)) { throw 'Keep Mappings.usmap beside the setup, or pass the matching local file with -MappingsFile.' }
$mapping = Get-Item -LiteralPath $MappingsFile
if ($mapping.Extension -ne '.usmap' -or $mapping.Length -lt 12 -or $mapping.Length -gt (32 * 1024 * 1024) -or
    (Test-InDirectory $mapping.FullName $queueRoot)) {
    throw 'Use the matching local ITR1 .usmap outside the queue.'
}
Assert-NotLink $mapping.FullName
if ($bundledMapping -and (Get-FileHash -LiteralPath $mapping.FullName -Algorithm SHA256).Hash -ne
    '3038a8c3d72bfc936e8716183afc4f199a2153c374a506448cf1bca2cea21fca') {
    throw 'Bundled Mappings.usmap does not match the ITR1 file. Extract a fresh copy of the ZIP.'
}

function Resolve-Oodle([string]$Library) {
    if (-not $Library) { return $null }
    $file = Get-Item -LiteralPath ($Library.Trim().Trim('"'))
    if ($file -isnot [IO.FileInfo] -or $file.Name -notmatch '^(oo2core_[0-9]+_win64|oodle-data-shared)\.dll$' -or
        (Test-InDirectory $file.FullName $queueRoot)) {
        throw 'Use a trusted local Oodle DLL from the game or your existing FModel, outside the queue.'
    }
    Assert-NotLink $file.FullName
    return $file.FullName
}
if (-not $OodleLibrary) {
    $codecDirectories = @((Join-Path $game.FullName 'Engine\Binaries\ThirdParty\Oodle'),
        (Join-Path $project.FullName 'Binaries\Win64'))
    $OodleLibrary = Get-ChildItem -LiteralPath $codecDirectories -Filter 'oo2core_*_win64.dll' -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^oo2core_[0-9]+_win64\.dll$' } | Sort-Object Name -Descending |
        Select-Object -First 1 -ExpandProperty FullName
    if (-not $OodleLibrary -and $legacy.oodleLibrary -and (Test-Path -LiteralPath $legacy.oodleLibrary -PathType Leaf)) {
        $OodleLibrary = $legacy.oodleLibrary
    }
}
$localOodle = Resolve-Oodle $OodleLibrary

$app = Join-Path $install 'app'
$exe = Join-Path $app 'EarlyVibes.ExportBridge.exe'
$cfgPath = Join-Path $install 'bridge.json'
$localMappings = Join-Path $install 'ITR1.usmap'
foreach ($path in @($app, $cfgPath, $localMappings, $exe, (Join-Path $install 'state'))) {
    if (Test-Path -LiteralPath $path) { Assert-NotLink $path }
}
New-Item -ItemType Directory -Force -Path $install | Out-Null
& $dotnet.Source publish (Join-Path $PSScriptRoot 'ExportBridge.csproj') -c Release -r win-x64 --self-contained true `
    -p:OutputType=WinExe -p:RestoreSources=https://api.nuget.org/v3/index.json -o $app
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Publish failed. No ITR1 task registered.' }

function Get-BridgeFailure([string]$Arguments) {
    $check = Start-Process -FilePath $exe -ArgumentList $Arguments -WorkingDirectory $install -Wait -PassThru
    if ($check.ExitCode -eq 0) { return $null }
    $lastError = Join-Path $app 'last-error.txt'
    if (Test-Path -LiteralPath $lastError -PathType Leaf) { return (Get-Content -LiteralPath $lastError -Raw).Trim() }
    return ('exit code ' + $check.ExitCode)
}
function Write-Itr1Config {
    @{
        game = 'itr1'; paksDirectory = $paks.FullName; appManifest = $manifest; queueDirectory = $queue
        mappingsFile = $localMappings; mappingsBuildId = $buildId; oodleLibrary = $localOodle
    } | ConvertTo-Json | Set-Content -LiteralPath $cfgPath -Encoding UTF8
}
$failure = Get-BridgeFailure '--self-test'
if ($failure) { throw "Bridge self-test failed. No ITR1 task registered. $failure" }
if ($mapping.FullName -ne $localMappings) { Copy-Item -LiteralPath $mapping.FullName -Destination $localMappings -Force }
Write-Itr1Config
$checkArgs = '--check-config "' + $cfgPath + '"'
$failure = Get-BridgeFailure $checkArgs
if ($failure -match 'oodle-library-(missing|unusable)') {
    $localOodle = Resolve-Oodle (Read-Host 'Trusted local Oodle DLL from your game or FModel .data folder')
    Write-Itr1Config
    $failure = Get-BridgeFailure $checkArgs
}
if ($failure) { throw "ITR1 source check failed. No ITR1 task registered. $failure" }

foreach ($path in @($queue, $inbox, $outbox)) {
    if (-not (Test-Path -LiteralPath $path -PathType Container)) { New-Item -ItemType Directory -Path $path | Out-Null }
    Assert-NotLink $path
}
# One preset, metadata-only bootstrap. The installed Bridge supports bounded VFS search; no bulk export is queued on install.
$sample = Join-Path $inbox 'itr1-sky-index-01.json'
if (-not (Test-Path -LiteralPath $sample)) {
    $temp = $sample + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        @{
            version = 1; game = 'itr1'; id = 'itr1-sky-index-01'; catalog = 'sky'; buildId = $buildId
        } | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
        [IO.File]::Move($temp, $sample)
    } finally {
        if (Test-Path -LiteralPath $temp -PathType Leaf) { Remove-Item -LiteralPath $temp }
    }
}

$who = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$principal = New-ScheduledTaskPrincipal -UserId $who -LogonType Interactive -RunLevel Limited
$trigger = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(1)) -RepetitionInterval (New-TimeSpan -Minutes 2)
$action = New-ScheduledTaskAction -Execute $exe -Argument ('--config "' + $cfgPath + '"') -WorkingDirectory $install
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 4)
Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
    -Description 'Read-only ITR1 stock-content search and exports from the separate itr1 queue. The ITR2 task is unchanged.' | Out-Null
Start-ScheduledTask -TaskName $taskName -TaskPath '\'
Write-Host 'ITR1 Bridge registered; ITR2 was not changed.'
Write-Host 'First result: EarlyVibes_Queue\itr1\outbox\itr1-sky-index-01.zip after Drive sync.'
