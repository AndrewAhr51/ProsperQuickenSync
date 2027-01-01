$ErrorActionPreference = 'Stop'
$taskName = 'ProsperQuickenSync Daily'
$project = 'C:\Users\andre\source\repos\ProsperQuickenSync\ProsperQuickenSync'
$projectFile = Join-Path $project 'ProsperQuickenSync.csproj'
if (-not (Test-Path $projectFile)) { throw "Project not found: $projectFile" }
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
$existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($existing) { throw "Task '$taskName' already exists. No changes made." }
$action = New-ScheduledTaskAction -Execute $dotnet -Argument 'run --no-build' -WorkingDirectory $project
$trigger = New-ScheduledTaskTrigger -Daily -At '08:00AM'
$principal = New-ScheduledTaskPrincipal -UserId ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 1) -StartWhenAvailable
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'Daily interactive Prosper transaction sync; Quicken CSV export remains manual.' | Out-Null
Get-ScheduledTask -TaskName $taskName | Select-Object TaskName, State
Write-Host 'Created daily 8:00 AM interactive task. Test manually in Task Scheduler while signed in.'
