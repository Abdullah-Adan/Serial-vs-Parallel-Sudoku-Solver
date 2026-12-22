@echo off
REM Runs the functional tests and the full benchmark, then opens the dashboard.
dotnet run -c Release -- all
if errorlevel 1 exit /b 1
start "" "%~dp0dashboard\dashboard.html"
