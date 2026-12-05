$ErrorActionPreference = 'Stop'
$taskName = 'Early Vibes Asset Export Bridge (ITR1)'
if (Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false
}
Write-Host 'ITR1 automatic export stopped. ITR2, Steam files, the queue and receipts were left intact.'
