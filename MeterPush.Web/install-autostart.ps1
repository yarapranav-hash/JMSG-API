# Makes the web page start by itself whenever Windows starts (and start again if it stops).
# Run once, in PowerShell "Run as administrator":   .\install-autostart.ps1
# It only registers the task; it does NOT start the page now. Stop the page you started by hand first,
# then start the task:   Start-ScheduledTask -TaskName MeterPushWeb     (or just restart the PC)
# Remove it again with:  .\remove-autostart.ps1
#Requires -RunAsAdministrator

$dir  = $PSScriptRoot
$name = 'MeterPushWeb'

if (-not (Test-Path "$dir\bin\Release\net7.0\MeterPush.Web.dll")) { throw "Build first: dotnet build -c Release (in $dir)" }

$action    = New-ScheduledTaskAction -Execute "$dir\run-forever.bat" -WorkingDirectory $dir
$trigger   = New-ScheduledTaskTrigger -AtStartup
$trigger.Delay = 'PT1M'    # wait 1 minute after boot so the network is up
$settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
             -MultipleInstances IgnoreNew -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest

Register-ScheduledTask -TaskName $name -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
Write-Host "Task '$name' registered: the page starts 1 minute after Windows starts, as SYSTEM, no one needs to log in."
Write-Host "It is not running yet. Stop the page you started by hand, then:  Start-ScheduledTask -TaskName $name"
