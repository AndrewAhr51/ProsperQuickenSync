$ErrorActionPreference = 'Stop'
$taskName = 'ProsperQuickenSync Daily'
$task = Get-ScheduledTask -TaskName $taskName -ErrorAction Stop
$trigger = New-ScheduledTaskTrigger -Weekly -WeeksInterval 1 -DaysOfWeek Tuesday,Wednesday,Thursday,Friday,Saturday -At '08:00AM'
Set-ScheduledTask -TaskName $taskName -Trigger $trigger | Out-Null
Write-Host 'Updated schedule: Tuesday through Saturday at 8:00 AM.'
(Get-ScheduledTask -TaskName $taskName).Triggers | Format-List StartBoundary,DaysOfWeek,WeeksInterval
