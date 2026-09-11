@echo off
rem starts the sts2-dev-mcp server for claude code. the update step runs first with stdin closed and its
rem stdout sent to stderr so nothing touches the mcp protocol stream, then dotnet inherits this window's stdio.
rem registered by scripts\install.ps1 as: cmd /c <repo>\scripts\launch.cmd
setlocal
set "HERE=%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%launch-update.ps1" <nul 1>&2
set "CURRENT=%HERE%..\dist\current.txt"
if not exist "%CURRENT%" (
  echo sts2-dev-mcp: no build available, run scripts\install.ps1 1>&2
  exit /b 1
)
set /p DLL=<"%CURRENT%"
dotnet "%DLL%"
