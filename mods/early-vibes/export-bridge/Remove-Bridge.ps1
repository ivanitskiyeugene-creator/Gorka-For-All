$ErrorActionPreference = 'Stop'
$taskName = 'Early Vibes Asset Export Bridge'
if (Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false
}
Write-Host 'Automatic export stopped. Game, Drive files, and local receipts were left untouched.'
