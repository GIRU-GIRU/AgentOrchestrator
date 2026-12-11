@echo off
rem Publishes sfx-mcp.exe (the sfx MCP server agents use to export SFX recorder takes) to SfxMcp\publish\, apart from Publish\ so
rem republishing Agent Manager never meets an sfx-mcp.exe a running agent holds open. Rerun only when SfxMcp or its Core code changes,
rem with no agent session using the sfx tools (an open sfx-mcp.exe cannot be replaced).
dotnet publish "%~dp0SfxMcp\SfxMcp.csproj" -c Release -r win-x64 --self-contained false -o "%~dp0SfxMcp\publish"
