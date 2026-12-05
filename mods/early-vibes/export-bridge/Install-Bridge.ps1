[CmdletBinding()]
param(
    [string]$QueueDirectory,
    [string]$SteamLibrary,
    [string]$MappingsFile,
    [string]$OodleLibrary
)
$ErrorActionPreference = 'Stop'
$taskName = 'Early Vibes Asset Export Bridge'
$install = Join-Path $env:LOCALAPPDATA 'EarlyVibes\ExportBridge'
$cfgPath = Join-Path $install 'bridge.json'
Write-Host 'Early Vibes Export Bridge 2.0 setup (generic asset search and extraction)'

function Test-InDirectory([string]$Path, [string]$Parent) {
    $child = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $base = [IO.Path]::GetFullPath($Parent).TrimEnd('\')
    return ($child -eq $base -or $child.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase))
}

if (Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue) {
    throw 'The bridge is already installed. Run Remove-Bridge.ps1 before reinstalling.'
}
$bundledApp = Join-Path $PSScriptRoot 'publish'
$bundledExe = Join-Path $bundledApp 'EarlyVibes.ExportBridge.exe'
$hasBundledPublish = Test-Path -LiteralPath $bundledExe -PathType Leaf
$dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue
if (-not $hasBundledPublish -and (-not $dotnet -or -not ((& $dotnet.Source --list-sdks) -match '^10\.'))) {
    throw 'This source-only setup needs the Microsoft .NET 10 SDK. Use the full Windows package to install without the SDK.'
}

# Inspect only local Steam library metadata. Windows paths never go to Drive.
$roots = @($SteamLibrary)
$steam = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -Name SteamPath -ErrorAction SilentlyContinue).SteamPath
if ($steam) {
    $roots += $steam
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path -LiteralPath $vdf -PathType Leaf) {
        foreach ($match in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '(?m)^\s*"path"\s+"([^"]+)"')) {
            $roots += $match.Groups[1].Value.Replace('\\','\')
        }
    }
}
$game = $null
foreach ($root in $roots | Where-Object { $_ } | Select-Object -Unique) {
    $candidate = Join-Path $root 'steamapps\appmanifest_2307350.acf'
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
    $text = Get-Content -LiteralPath $candidate -Raw
    $name = [regex]::Match($text, '"installdir"\s+"([^"/\\:]+)"')
    $builds = [regex]::Matches($text, '"buildid"\s+"([1-9][0-9]{0,19})"')
    if (-not $name.Success -or $name.Groups[1].Value -in @('.', '..') -or $builds.Count -ne 1) { continue }
    $gameCandidate = Join-Path (Join-Path $root 'steamapps\common') $name.Groups[1].Value
    $paksCandidate = Join-Path $gameCandidate 'IntoTheRadius2\Content\Paks'
    if (Test-Path -LiteralPath (Join-Path $paksCandidate 'pakchunk0-Windows.utoc') -PathType Leaf) {
        $game = (Resolve-Path -LiteralPath $gameCandidate).Path
        $manifest = (Resolve-Path -LiteralPath $candidate).Path
        $paks = (Resolve-Path -LiteralPath $paksCandidate).Path
        $buildId = $builds[0].Groups[1].Value
        break
    }
}
if (-not $game) { throw 'Steam PC installation not found. Use -SteamLibrary with the folder containing steamapps.' }
Write-Host "Found Steam ITR2 build $buildId."

if (-not $QueueDirectory) { $QueueDirectory = Read-Host 'Local path to the private EarlyVibes_Queue folder in Google Drive Desktop' }
$QueueDirectory = $QueueDirectory.Trim().Trim('"')
if (-not $QueueDirectory -or -not (Test-Path -LiteralPath $QueueDirectory -PathType Container)) {
    throw 'Select the existing synced EarlyVibes_Queue folder, not a drive.google.com URL.'
}
$QueueDirectory = (Resolve-Path -LiteralPath $QueueDirectory).Path
$driveRoot = [IO.Path]::GetPathRoot($QueueDirectory)
$QueueDirectory = $QueueDirectory.TrimEnd('\')
if ($QueueDirectory -eq $driveRoot.TrimEnd('\') -or
    (Test-InDirectory $QueueDirectory $game) -or (Test-InDirectory $game $QueueDirectory) -or
    (Test-InDirectory $QueueDirectory $install) -or (Test-InDirectory $install $QueueDirectory) -or
    (Test-InDirectory $PSScriptRoot $QueueDirectory)) {
    throw 'Use a dedicated queue folder. Keep the installation and extracted setup outside the queue and game.'
}
foreach ($leaf in @('inbox', 'outbox')) {
    $dir = Join-Path $QueueDirectory $leaf
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
        New-Item -ItemType Directory -Path $dir | Out-Null
    }
    if ((Get-Item -LiteralPath $dir -Force).LinkType -in @('Junction', 'SymbolicLink')) {
        throw 'Queue subfolders must not be links or junctions.'
    }
}

if (-not $MappingsFile) { $MappingsFile = Read-Host "Matching .usmap for build $buildId (press Enter for Raw only)" }
$localMappings = $null
$mappingsBuildId = $null
if ($MappingsFile) {
    $MappingsFile = $MappingsFile.Trim().Trim('"')
    $MappingsFile = (Resolve-Path -LiteralPath $MappingsFile).Path
    if (([IO.Path]::GetExtension($MappingsFile) -ne '.usmap') -or
        -not (Test-Path -LiteralPath $MappingsFile -PathType Leaf) -or
        (Test-InDirectory $MappingsFile $QueueDirectory)) {
        throw 'Use the matching local .usmap outside the sync folder.'
    }
    $localMappings = Join-Path $install 'ITR2.usmap'
    $mappingsBuildId = $buildId
}

if (-not $OodleLibrary) {
    $dirs = @((Join-Path $game 'Engine\Binaries\ThirdParty\Oodle'), (Join-Path $game 'IntoTheRadius2\Binaries\Win64'))
    $OodleLibrary = Get-ChildItem -LiteralPath $dirs -Filter 'oo2core_*_win64.dll' -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^oo2core_[0-9]+_win64\.dll$' } | Sort-Object Name -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
function Resolve-Oodle([string]$Library) {
    if (-not $Library) { return $null }
    $Library = $Library.Trim().Trim('"')
    $resolved = (Resolve-Path -LiteralPath $Library).Path
    if ((Split-Path -Leaf $resolved) -notmatch '^(oo2core_[0-9]+_win64|oodle-data-shared)\.dll$' -or
        -not (Test-Path -LiteralPath $resolved -PathType Leaf) -or
        (Test-InDirectory $resolved $QueueDirectory)) {
        throw 'Use the trusted local Oodle DLL from the game or FModel outside the queue.'
    }
    return $resolved
}
# Keep this nullable: assigning $null back to the [string] parameter produces an empty string.
$localOodle = Resolve-Oodle $OodleLibrary

$app = Join-Path $install 'app'
$exe = Join-Path $app 'EarlyVibes.ExportBridge.exe'
New-Item -ItemType Directory -Force -Path $install, $app | Out-Null
if ($hasBundledPublish) {
    $requiredPublishFiles = @('EarlyVibes.ExportBridge.exe', 'EarlyVibes.ExportBridge.dll',
        'EarlyVibes.ExportBridge.deps.json', 'EarlyVibes.ExportBridge.runtimeconfig.json')
    foreach ($name in $requiredPublishFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $bundledApp $name) -PathType Leaf)) {
            throw "Bundled Windows publish is incomplete ($name). No task registered."
        }
    }
    Copy-Item -Path (Join-Path $bundledApp '*') -Destination $app -Recurse -Force
    Write-Host 'Using the bundled self-contained Windows x64 build.'
} else {
    & $dotnet.Source publish (Join-Path $PSScriptRoot 'ExportBridge.csproj') -c Release -r win-x64 --self-contained true `
        -p:OutputType=WinExe -p:RestoreSources=https://api.nuget.org/v3/index.json -o $app
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Publish failed. No task registered.' }
}
function Get-BridgeFailure([string]$Arguments) {
    $check = Start-Process -FilePath $exe -ArgumentList $Arguments -WorkingDirectory $install -Wait -PassThru
    if ($check.ExitCode -eq 0) { return $null }
    $lastError = Join-Path $app 'last-error.txt'
    if (Test-Path -LiteralPath $lastError -PathType Leaf) {
        return (Get-Content -LiteralPath $lastError -Raw).Trim()
    }
    return ('exit code ' + $check.ExitCode)
}
function Write-BridgeConfig {
    @{
        paksDirectory = $paks; appManifest = $manifest; queueDirectory = $QueueDirectory
        mappingsFile = $localMappings; mappingsBuildId = $mappingsBuildId; oodleLibrary = $localOodle
    } | ConvertTo-Json | Set-Content -LiteralPath $cfgPath -Encoding UTF8
}
$failure = Get-BridgeFailure '--self-test'
if ($failure) { throw "Queue self-test failed. No task registered. $failure" }
if ($localMappings -and $MappingsFile -ne $localMappings) {
    Copy-Item -LiteralPath $MappingsFile -Destination $localMappings -Force
}
Write-BridgeConfig
$checkArgs = '--check-config "' + $cfgPath + '"'
$failure = Get-BridgeFailure $checkArgs
if ($failure -match 'oodle-library-(missing|unusable)') {
    Write-Host 'No usable game codec was found. FModel keeps its own in the Output folder under .data.'
    $localOodle = Resolve-Oodle (Read-Host 'Local path to oo2core_*_win64.dll or oodle-data-shared.dll from FModel')
    Write-BridgeConfig
    $failure = Get-BridgeFailure $checkArgs
}
if ($failure) { throw "Configuration check failed. No task registered. $failure" }

$sample = Join-Path $QueueDirectory 'inbox\ash-source-01.json'
if (-not (Test-Path -LiteralPath $sample -PathType Leaf)) {
    # Same-directory rename; never let the watcher see a partial request.
    $temp = $sample + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ash-source-01.json') -Destination $temp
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
    -Description 'Searches/exports approved stock ITR2 content paths as the current Windows user. Does not write to the game.' | Out-Null
Start-ScheduledTask -TaskName $taskName -TaskPath '\'
Write-Host "Registered '$taskName'. The first export runs when Drive is available and the game is closed."
