@echo off
rem Keeps the web page running: starts it, and starts it again 30 s after it stops or crashes.
rem Used by the scheduled task "MeterPushWeb" (install-autostart.ps1), which starts it when Windows starts.
rem It never starts a second copy: if port 5080 is already in use (for example you started start-web.bat by hand) it waits.
cd /d "%~dp0"
if not exist logs mkdir logs

:loop
netstat -ano | find ":5080 " | find "LISTENING" >nul
if not errorlevel 1 (
  ping -n 61 127.0.0.1 >nul
  goto loop
)
echo %date% %time% starting >> logs\autostart.log
"C:\Program Files\dotnet\dotnet.exe" bin\Release\net7.0\MeterPush.Web.dll > logs\web.log 2>&1
echo %date% %time% stopped (exit code %errorlevel%), starting again in 30 s >> logs\autostart.log
ping -n 31 127.0.0.1 >nul
goto loop
