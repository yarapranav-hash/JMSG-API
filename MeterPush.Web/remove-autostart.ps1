# Removes the automatic start. Run in PowerShell "Run as administrator":   .\remove-autostart.ps1
# A page that is running keeps running; stop it with Ctrl+C or: Stop-ScheduledTask -TaskName MeterPushWeb
#Requires -RunAsAdministrator

Unregister-ScheduledTask -TaskName 'MeterPushWeb' -Confirm:$false
Write-Host "Task 'MeterPushWeb' removed."
