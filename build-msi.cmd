@echo off
setlocal
pushd "%~dp0" || exit /b 1

set "BGDESK_WIX=wix"
where wix >nul 2>&1
if errorlevel 1 (
    set "BGDESK_WIX=%~dp0target\wix5\wix.exe"
    if not exist "%~dp0target\wix5\wix.exe" (
        dotnet tool install wix --version 5.0.2 --tool-path "%~dp0target\wix5"
        if errorlevel 1 goto :failed
    )
)

pwsh -NoProfile -File "%~dp0build-msi.ps1" -Wix "%BGDESK_WIX%" %*
if errorlevel 1 goto :failed
popd
exit /b 0

:failed
popd
exit /b 1
