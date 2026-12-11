@echo off
rem The orchestrator (Tools/Orchestrator/orchestration.md). orch\bin\orch.exe is never run in place: a running exe cannot be replaced, so
rem installing a new one would fail on it. Each version (orch\bin\orch.version) is copied once to Saved\Orchestration\run\<version>
rem and run from there. AgentManager\publish-orch.cmd --install builds and installs orch\bin.
setlocal
set "ORCH_BIN=%~dp0orch\bin"
if not exist "%ORCH_BIN%\orch.exe" goto missing
set "ORCH_VERSION="
if exist "%ORCH_BIN%\orch.version" set /p ORCH_VERSION=<"%ORCH_BIN%\orch.version"
if not defined ORCH_VERSION goto installed
set "ORCH_RUN=%~dp0..\..\Saved\Orchestration\run"
if not exist "%ORCH_RUN%\%ORCH_VERSION%\orch.exe" call :stage
if not exist "%ORCH_RUN%\%ORCH_VERSION%\orch.exe" goto installed
"%ORCH_RUN%\%ORCH_VERSION%\orch.exe" %*
exit /b %ERRORLEVEL%
:installed
"%ORCH_BIN%\orch.exe" %*
exit /b %ERRORLEVEL%
:missing
echo ORCHESTRATOR: orch.exe is not installed in %ORCH_BIN%. Build it with AgentManager\publish-orch.cmd --install ^<project root^> (needs the .NET 10 SDK). 1>&2
exit /b 1
:stage
set "ORCH_STAGE=%ORCH_VERSION%.%RANDOM%%RANDOM%"
mkdir "%ORCH_RUN%\%ORCH_STAGE%" 2>nul || exit /b 0
copy /y "%ORCH_BIN%\orch.exe" "%ORCH_RUN%\%ORCH_STAGE%\" >nul 2>&1 && copy /y "%ORCH_BIN%\e_sqlite3.dll" "%ORCH_RUN%\%ORCH_STAGE%\" >nul 2>&1 && ren "%ORCH_RUN%\%ORCH_STAGE%" "%ORCH_VERSION%" 2>nul
if exist "%ORCH_RUN%\%ORCH_STAGE%" rd /s /q "%ORCH_RUN%\%ORCH_STAGE%" 2>nul
exit /b 0
