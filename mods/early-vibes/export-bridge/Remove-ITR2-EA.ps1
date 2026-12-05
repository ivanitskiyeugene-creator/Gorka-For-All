$ErrorActionPreference = 'Stop'
$taskName = 'Early Vibes Asset Export Bridge (ITR2 EA)'
if (Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false
}
Write-Host 'Only the ITR2 EA automatic export was stopped. All files and other bridges were left intact.'
