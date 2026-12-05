[CmdletBinding()]
param([string]$OodleLibrary)

$ErrorActionPreference = 'Stop'
$taskName = 'Early Vibes Asset Export Bridge (ITR2 EA)'
$oldBridge = Join-Path $env:LOCALAPPDATA 'EarlyVibes\ExportBridge'
$install = Join-Path $env:LOCALAPPDATA 'EarlyVibes\ExportBridge-ITR2-EA'
$game = 'E:\SteamLibrary\steamapps\common\ITR2 Old'

function Test-Under([string]$Path, [string]$Root) {
    $child = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $parent = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    return ($child -eq $parent -or $child.StartsWith($parent + '\', [StringComparison]::OrdinalIgnoreCase))
}
function Assert-NotLink([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.LinkType -in @('Junction', 'SymbolicLink')) { throw "Use a real directory or file, not a link: $Path" }
}

Write-Host 'Early Vibes Bridge v3 - ITR2 EA 0.11.0 / pouch scale'
if (Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue) {
    Write-Host 'The ITR2 EA task already exists. No settings changed.'
    return
}
if (Get-Process -Name 'IntoTheRadius2-Win64-Shipping' -ErrorAction SilentlyContinue) {
    throw 'Close ITR2, then run this same CMD again.'
}
if (-not (Test-Path -LiteralPath $game -PathType Container)) {
    throw "EA-LAYOUT: folder not found: $game"
}
Assert-NotLink $game

# Only read the directory of the existing private queue and the local codec.
$oldConfig = Join-Path $oldBridge 'bridge.json'
if (-not (Test-Path -LiteralPath $oldConfig -PathType Leaf)) { throw 'The existing ITR2 bridge configuration was not found. Do not reinstall it; report this line.' }
$legacy = Get-Content -LiteralPath $oldConfig -Raw | ConvertFrom-Json
if (-not $legacy.queueDirectory -or -not (Test-Path -LiteralPath $legacy.queueDirectory -PathType Container)) {
    throw 'Open Google Drive for desktop and wait for the existing EarlyVibes_Queue to appear, then retry.'
}
$queueRoot = (Get-Item -LiteralPath $legacy.queueDirectory).FullName
$livePaks = Get-Item -LiteralPath $legacy.paksDirectory
$live = $livePaks.Parent.Parent.Parent.FullName
if ((Test-Under $game $live) -or (Test-Under $live $game) -or
    $queueRoot.TrimEnd('\') -eq [IO.Path]::GetPathRoot($queueRoot).TrimEnd('\') -or
    (Test-Under $queueRoot $game) -or (Test-Under $game $queueRoot) -or
    (Test-Under $queueRoot $live) -or (Test-Under $live $queueRoot) -or
    (Test-Under $queueRoot $install) -or (Test-Under $install $queueRoot) -or
    (Test-Under $install $game) -or (Test-Under $install $live) -or
    (Test-Under $PSScriptRoot $queueRoot) -or (Test-Under $PSScriptRoot $game) -or
    (Test-Under $PSScriptRoot $live)) {
    throw 'Extract the EA bridge into a separate folder outside Steam and the queue (e.g. Downloads).'
}
$queue = Join-Path $queueRoot 'itr2-ea'
$inbox = Join-Path $queue 'inbox'
$outbox = Join-Path $queue 'outbox'
$app = Join-Path $install 'app'
$exe = Join-Path $app 'EarlyVibes.ExportBridge.exe'
$config = Join-Path $install 'bridge.json'
$layoutPath = Join-Path $app 'ea-layout.json'
foreach ($path in @($queue, $inbox, $outbox, (Split-Path -Parent $install), $install, $app, (Join-Path $install 'state'))) {
    if (Test-Path -LiteralPath $path) {
        if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "Expected a directory: $path" }
        Assert-NotLink $path
    }
}
foreach ($path in @($config, $exe, $layoutPath, (Join-Path $app 'last-error.txt'))) {
    if (Test-Path -LiteralPath $path) { Assert-NotLink $path }
}

function Find-Oodle([string]$Requested) {
    if ($Requested) {
        $choices = @($Requested)
    } else {
        $choices = @($legacy.oodleLibrary)
        $codecDirs = @((Join-Path $game 'Engine\Binaries\ThirdParty\Oodle\Win64'),
                       (Join-Path $game 'IntoTheRadius2\Binaries\Win64'))
        # A copied Windows install can have an extra folder above Content.
        $content = (Get-Item -LiteralPath $layout.paksDirectory).Parent
        if ($content -and $content.Name -eq 'Content' -and $content.Parent) {
            $project = $content.Parent
            if (Test-Under $project.FullName $game) {
                $codecDirs += Join-Path $project.FullName 'Binaries\Win64'
                if ($project.Parent -and (Test-Under $project.Parent.FullName $game)) {
                    $codecDirs += Join-Path $project.Parent.FullName 'Engine\Binaries\ThirdParty\Oodle\Win64'
                }
            }
        }
        foreach ($dir in $codecDirs | Select-Object -Unique) {
            if (Test-Path -LiteralPath $dir -PathType Container) {
                Assert-NotLink $dir
                $choices += @(Get-ChildItem -LiteralPath $dir -Filter 'oo2core_*_win64.dll' -File |
                    Sort-Object Name -Descending | Select-Object -ExpandProperty FullName)
            }
        }
    }
    foreach ($choice in $choices) {
        if (-not $choice -or -not (Test-Path -LiteralPath $choice -PathType Leaf)) { continue }
        $file = Get-Item -LiteralPath $choice
        if ($file.Name -notmatch '^(oo2core_[0-9]+_win64|oodle-data-shared)\.dll$' -or (Test-Under $file.FullName $queueRoot)) { continue }
        Assert-NotLink $file.FullName
        return $file.FullName
    }
    if ($Requested) { throw 'Use the trusted local Oodle DLL already used by FModel or the bridge, outside the queue.' }
    return $null # The published CUE4Parse may provide its own local codec.
}
$dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue
if (-not $dotnet -or -not ((& $dotnet.Source --list-sdks) -match '^10\.')) {
    throw 'The Microsoft .NET 10 SDK already used by the ITR2 bridge is required.'
}

New-Item -ItemType Directory -Force -Path $install | Out-Null
& $dotnet.Source publish (Join-Path $PSScriptRoot 'ExportBridge.csproj') -c Release -r win-x64 --self-contained true `
    -p:OutputType=WinExe -p:RestoreSources=https://api.nuget.org/v3/index.json -o $app
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'EA bridge build failed. No EA task registered.' }

function Invoke-BridgeCheck([string]$Arguments) {
    $check = Start-Process -FilePath $exe -ArgumentList $Arguments -WorkingDirectory $install -Wait -PassThru
    if ($check.ExitCode -eq 0) { return }
    $log = Join-Path $app 'last-error.txt'
    $detail = if (Test-Path -LiteralPath $log -PathType Leaf) { ((Get-Content -LiteralPath $log -Raw -Encoding UTF8).Trim() -replace '^\S+ ', '') } else { $check.ExitCode }
    if ($detail -like 'EA-LAYOUT:*') { Write-Host $detail }
    else { Write-Host "EA-LAYOUT: $detail" }
    throw 'EA bridge check did not pass. No EA task registered.'
}
Invoke-BridgeCheck ('--locate-ea "' + $game + '" "' + $livePaks.FullName.TrimEnd('\') + '"')
$layout = Get-Content -LiteralPath $layoutPath -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not (Test-Under $layout.paksDirectory $game)) { throw 'EA-LAYOUT: archive is outside the specified old folder.' }
Write-Host "EA archive directory: $($layout.paksDirectory)"
$archiveNames = @($layout.eaTocHashes.PSObject.Properties | ForEach-Object { $_.Name }) -join ', '
Write-Host "EA stock index: $archiveNames"
$localOodle = Find-Oodle $OodleLibrary
Invoke-BridgeCheck '--self-test'
@{
    game = 'itr2-ea'; eaRoot = $game; paksDirectory = $layout.paksDirectory; queueDirectory = $queue
    eaTocHashes = $layout.eaTocHashes; oodleLibrary = $localOodle
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config -Encoding UTF8
Invoke-BridgeCheck ('--check-config "' + $config + '"')

foreach ($dir in @($queue, $inbox, $outbox)) {
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    Assert-NotLink $dir
}
$seed = Join-Path $inbox 'ea-pouch-index-01.json'
if (-not (Test-Path -LiteralPath $seed)) {
    $tmp = $seed + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        '{"version":1,"id":"ea-pouch-index-01","game":"itr2-ea","catalog":"pouch-scale"}' |
            Set-Content -LiteralPath $tmp -Encoding UTF8
        [IO.File]::Move($tmp, $seed)
    } finally {
        if (Test-Path -LiteralPath $tmp -PathType Leaf) { Remove-Item -LiteralPath $tmp }
    }
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$principal = New-ScheduledTaskPrincipal -UserId $identity -LogonType Interactive -RunLevel Limited
$trigger = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(1)) -RepetitionInterval (New-TimeSpan -Minutes 2)
$action = New-ScheduledTaskAction -Execute $exe -Argument ('--config "' + $config + '"') -WorkingDirectory $install
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 4)
Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
    -Description 'Read-only EA exports from ITR2 Old, separate from the current Steam game and ITR1.' | Out-Null
Start-ScheduledTask -TaskName $taskName -TaskPath '\'
Write-Host 'ITR2 EA Bridge registered. Existing bridges and Steam files were not changed.'
Write-Host 'First result: EarlyVibes_Queue\itr2-ea\outbox\ea-pouch-index-01.zip after Drive sync.'
