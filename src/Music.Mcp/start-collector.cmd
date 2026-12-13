@echo off
rem Runs only the Uppbeat collector + listening page (http://localhost:8766/listen), e.g. while VS Code is closed.
cd /d "%~dp0"
dotnet bin\Release\net10.0\Music.Mcp.dll serve
