@echo off
rem Publishes orch.exe (Native AOT) to Orch\publish\. The native link step finds MSVC through vswhere, which is not on PATH by default.
rem
rem   publish-orch.cmd --install [<project root>]
rem
rem also copies orch.exe and e_sqlite3.dll into <project root>\Tools\Orchestrator\orch\bin (default: this repository's root) and stamps
rem bin\orch.version with the first 16 hex digits of the exe's SHA-256. orch.cmd runs each version from its own copy under
rem Saved\Orchestration\run\<version>, so nothing runs the installed exe and installing again never fails on a running one.
setlocal
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
dotnet publish "%~dp0Orch\Orch.csproj" -c Release -r win-x64 -o "%~dp0Orch\publish" || exit /b 1
if /i not "%~1"=="--install" exit /b 0
set "ROOT=%~2"
if not defined ROOT set "ROOT=%~dp0.."
set "BIN=%ROOT%\Tools\Orchestrator\orch\bin"
if not exist "%BIN%" mkdir "%BIN%" || exit /b 1
copy /y "%~dp0Orch\publish\orch.exe" "%BIN%\orch.exe" >nul || exit /b 1
copy /y "%~dp0Orch\publish\e_sqlite3.dll" "%BIN%\e_sqlite3.dll" >nul || exit /b 1
set "HASH="
for /f "skip=1 delims=" %%H in ('certutil -hashfile "%BIN%\orch.exe" SHA256') do if not defined HASH set "HASH=%%H"
set "HASH=%HASH: =%"
> "%BIN%\orch.version" echo %HASH:~0,16%
echo Installed orch.exe %HASH:~0,16% in %BIN%
