[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'

# One-time, local-only refresh for the pinned 905 export. No game assets,
# FModel exports, or user-supplied file paths are read or changed.
$taskName = 'Early Vibes Asset Export Bridge'
$targetBuild = '26899127'
$targetAppId = '2307350'
$mappingName = 'ITR2-1-2-5.usmap'
$mappingSha256 = '8b5ecd9d0f5392c1bd728051bf7d49c28e2e5f44473323a2deb4bc1bd4cb5e17'
$expectedRequests = @(
    @{ Id = 'fragment-v20-body-invisible-properties-01'; Sha256 = '0766ea15e8b071e99debfde31dff865d6cdac69fb1f159e244da03b22c61a4c5'; Count = 1 },
    @{ Id = 'fragment-v20-fx-candidates-05'; Sha256 = '492007173f149dab15a9152c48ae60bf460b1f187ae4045155e0e8174eaeaccb'; Count = 8 },
    @{ Id = 'fragment-v20-fx-candidates-06'; Sha256 = 'b425e1b21beab8c2fcd4acd1883b96b1cae220ed0f2dd889659dae81a8d850c1'; Count = 6 }
)

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-InDirectory([string]$Path, [string]$Parent) {
    $child = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $base = [IO.Path]::GetFullPath($Parent).TrimEnd('\')
    return $child.Equals($base, [StringComparison]::OrdinalIgnoreCase) -or
        $child.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Write-AtomicText([string]$Path, [string]$Text) {
    $temporary = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($temporary, $Text, [Text.UTF8Encoding]::new($false))
        if (Test-Path -LiteralPath $Path -PathType Leaf) {
            $backup = $Path + '.pre-905-' + [guid]::NewGuid().ToString('N') + '.bak'
            [IO.File]::Replace($temporary, $Path, $backup, $true)
            Write-Host "Previous local config kept at: $backup"
        } else {
            [IO.File]::Move($temporary, $Path)
        }
    } finally {
        if (Test-Path -LiteralPath $temporary -PathType Leaf) {
            Remove-Item -LiteralPath $temporary -Force
        }
    }
}

$install = Join-Path $env:LOCALAPPDATA 'EarlyVibes\ExportBridge'
$configPath = Join-Path $install 'bridge.json'
$exe = Join-Path $install 'app\EarlyVibes.ExportBridge.exe'
$sourceMapping = Join-Path $PSScriptRoot $mappingName
$targetMapping = Join-Path $install 'ITR2-1-2-5-26899127.usmap'

if (-not (Test-Path -LiteralPath $configPath -PathType Leaf) -or
    -not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw 'Existing Early Vibes Bridge installation was not found. No files were changed.'
}
if (-not (Test-Path -LiteralPath $sourceMapping -PathType Leaf)) {
    throw "The synced mapping file '$mappingName' is missing. Wait for Drive sync, then run this helper again. No requests were queued."
}
if ((Get-Sha256 $sourceMapping) -ne $mappingSha256) {
    throw 'The synced mapping file failed its pinned SHA-256 check. No local config or queue files were changed.'
}

$task = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
if (-not $task) { throw 'The existing Bridge scheduled task was not found. No local config or queue files were changed.' }

$config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
if ($config.game -and $config.game -ne 'itr2') {
    throw 'This helper only refreshes the Steam ITR2 Bridge profile. No local config or queue files were changed.'
}
if (-not $config.appManifest -or -not (Test-Path -LiteralPath $config.appManifest -PathType Leaf) -or
    -not $config.paksDirectory -or -not (Test-Path -LiteralPath $config.paksDirectory -PathType Container) -or
    -not $config.queueDirectory -or -not (Test-Path -LiteralPath $config.queueDirectory -PathType Container)) {
    throw 'The existing Bridge config does not point to a complete local Steam/queue setup. No local config or queue files were changed.'
}

$manifestText = Get-Content -LiteralPath $config.appManifest -Raw
$appIds = [regex]::Matches($manifestText, '(?m)^[ \t]*"appid"[ \t]+"([0-9]+)"[ \t]*\r?$')
$buildIds = [regex]::Matches($manifestText, '(?m)^[ \t]*"buildid"[ \t]+"([1-9][0-9]{0,19})"[ \t]*\r?$')
if ($appIds.Count -ne 1 -or $appIds[0].Groups[1].Value -ne $targetAppId -or
    $buildIds.Count -ne 1 -or $buildIds[0].Groups[1].Value -ne $targetBuild) {
    throw 'The installed Steam manifest is not the pinned 905 target. No local config or queue files were changed.'
}

$queue = [IO.Path]::GetFullPath([string]$config.queueDirectory)
$inbox = Join-Path $queue 'inbox'
$outbox = Join-Path $queue 'outbox'
$state = Join-Path $install 'state'
if (-not (Test-Path -LiteralPath $inbox -PathType Container) -or
    -not (Test-Path -LiteralPath $outbox -PathType Container) -or
    (Get-Item -LiteralPath $inbox -Force).LinkType -in @('Junction', 'SymbolicLink') -or
    (Get-Item -LiteralPath $outbox -Force).LinkType -in @('Junction', 'SymbolicLink')) {
    throw 'The local Bridge inbox/outbox layout is invalid. No local config or queue files were changed.'
}
if (Test-InDirectory $targetMapping $queue) {
    throw 'The local mapping target resolves inside the synced queue. No local config or queue files were changed.'
}

$requestsToQueue = @()
$alreadyPresentCount = 0
foreach ($request in $expectedRequests) {
    $source = Join-Path $PSScriptRoot ($request.Id + '.json')
    $destination = Join-Path $inbox ($request.Id + '.json')
    $output = Join-Path $outbox ($request.Id + '.zip')
    $rejected = Join-Path $outbox ($request.Id + '.rejected.json')
    $receipt = Join-Path $state ($request.Id + '.done')
    if (-not (Test-Path -LiteralPath $source -PathType Leaf) -or
        (Get-Sha256 $source) -ne $request.Sha256) {
        throw "Prepared request '$($request.Id)' failed its SHA-256 check. No local config or queue files were changed."
    }
    $body = Get-Content -LiteralPath $source -Raw | ConvertFrom-Json
    if ($body.id -ne $request.Id -or $body.buildId -ne $targetBuild -or
        $body.game -or $body.assets.Count -ne $request.Count -or
        @($body.assets | Where-Object { $_.export -ne 'properties' -or $_.path -notmatch '\.uasset$' }).Count -ne 0) {
        throw "Prepared request '$($request.Id)' does not match the safe Properties-only request policy. No local config or queue files were changed."
    }
    $alreadyPresent = (Test-Path -LiteralPath $destination) -or (Test-Path -LiteralPath $output) -or
        (Test-Path -LiteralPath $rejected) -or (Test-Path -LiteralPath $receipt)
    if ($alreadyPresent) { $alreadyPresentCount++ } else { $requestsToQueue += $request }
}

# Install the verified, pinned map beside the local Bridge (never in Drive/queue).
$temporaryMapping = $targetMapping + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    Copy-Item -LiteralPath $sourceMapping -Destination $temporaryMapping
    if ((Get-Sha256 $temporaryMapping) -ne $mappingSha256) {
        throw 'The local mapping copy failed its SHA-256 check. The Bridge config was not changed.'
    }
    if (Test-Path -LiteralPath $targetMapping -PathType Leaf) {
        if ((Get-Sha256 $targetMapping) -eq $mappingSha256) {
            Remove-Item -LiteralPath $temporaryMapping -Force
        } else {
            $mappingBackup = $targetMapping + '.pre-905-' + [guid]::NewGuid().ToString('N') + '.bak'
            [IO.File]::Replace($temporaryMapping, $targetMapping, $mappingBackup, $true)
            Write-Host "Previous local mapping kept at: $mappingBackup"
        }
    } else {
        [IO.File]::Move($temporaryMapping, $targetMapping)
    }
} finally {
    if (Test-Path -LiteralPath $temporaryMapping -PathType Leaf) {
        Remove-Item -LiteralPath $temporaryMapping -Force
    }
}

$config.mappingsFile = $targetMapping
$config.mappingsBuildId = $targetBuild
$checkPath = Join-Path $install ('.bridge-905-check-' + [guid]::NewGuid().ToString('N') + '.json')
try {
    $json = $config | ConvertTo-Json -Depth 20
    [IO.File]::WriteAllText($checkPath, $json, [Text.UTF8Encoding]::new($false))
    $checkOutput = & $exe '--check-config' $checkPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        $detail = ($checkOutput | ForEach-Object { [string]$_ }) -join ' '
        throw "Installed Bridge rejected the refreshed config: $detail. No request files were queued."
    }
} finally {
    if (Test-Path -LiteralPath $checkPath -PathType Leaf) {
        Remove-Item -LiteralPath $checkPath -Force
    }
}

Write-AtomicText $configPath ($config | ConvertTo-Json -Depth 20)
if ($requestsToQueue.Count -gt 0) {
    foreach ($request in $requestsToQueue) {
        $source = Join-Path $PSScriptRoot ($request.Id + '.json')
        $destination = Join-Path $inbox ($request.Id + '.json')
        $temporaryRequest = $destination + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
        try {
            Copy-Item -LiteralPath $source -Destination $temporaryRequest
            if ((Get-Sha256 $temporaryRequest) -ne $request.Sha256) {
                throw "Queue copy for '$($request.Id)' failed SHA-256 verification."
            }
            [IO.File]::Move($temporaryRequest, $destination)
        } finally {
            if (Test-Path -LiteralPath $temporaryRequest -PathType Leaf) {
                Remove-Item -LiteralPath $temporaryRequest -Force
            }
        }
    }
    Write-Host ("Queued {0} fresh 905 Properties-only request(s) after validating the local mapping pin; skipped {1} existing ID(s)." -f $requestsToQueue.Count, $alreadyPresentCount)
} else {
    Write-Host 'All three request IDs already exist in local queue/state; no request was replayed.'
}
Write-Host 'Bridge mapping pin refreshed for the verified 905 target. The scheduled Bridge will process the queue on its next poll when ITR2 is closed.'
