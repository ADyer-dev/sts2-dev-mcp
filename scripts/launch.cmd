@echo off
rem starts the sts2-dev-mcp server for claude code. the update step runs first with stdin closed and its
rem stdout sent to stderr so nothing touches the mcp protocol stream, then dotnet inherits this window's stdio.
rem registered by scripts\install.ps1 as: cmd /c <repo>\scripts\launch.cmd
setlocal
set "HERE=%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%launch-update.ps1" <nul 1>&2
for %%I in ("%HERE%..") do set "REPO=%%~fI"
set "CURRENT=%REPO%\dist\current.txt"
if not exist "%CURRENT%" (
  echo sts2-dev-mcp: no build available, run scripts\install.ps1 1>&2
  exit /b 1
)
set /p DLL=<"%CURRENT%"
if not exist "%DLL%" (
  echo sts2-dev-mcp: build listed in dist\current.txt is missing, run scripts\install.ps1 1>&2
  exit /b 1
)
dotnet "%DLL%"
