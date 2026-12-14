@echo off
setlocal
if not exist "%~dp0portable\Atlas.exe" (
    echo Atlas files are missing. Extract the entire ZIP and open Atlas.cmd from the extracted folder.
    pause
    exit /b 1
)
start "" /D "%~dp0portable" "%~dp0portable\Atlas.exe"
