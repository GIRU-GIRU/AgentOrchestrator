@echo off
rem Publishes orch.exe (Native AOT) to Orch\publish\. The native link step finds MSVC through vswhere, which is not on PATH by default.
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
dotnet publish "%~dp0Orch\Orch.csproj" -c Release -r win-x64 -o "%~dp0Orch\publish"
