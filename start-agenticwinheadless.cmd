@echo off
setlocal
set "BGDESK_INSTALL_DIR=%LOCALAPPDATA%\Programs\AgenticWinHeadless"
for /f "usebackq delims=" %%I in (`powershell.exe -NoProfile -Command "$p = (Get-ItemProperty -LiteralPath 'HKCU:\Software\AgenticWinHeadless\Installer' -Name InstallDir -ErrorAction SilentlyContinue).InstallDir; if ($p) { $p }"`) do set "BGDESK_INSTALL_DIR=%%I"
if not exist "%BGDESK_INSTALL_DIR%\agenticwinheadless.exe" (
    echo AgenticWinHeadless is not installed in "%BGDESK_INSTALL_DIR%".
    echo Run deploy-agenticwinheadless.cmd or install the MSI first.
    exit /b 1
)
"%BGDESK_INSTALL_DIR%\agenticwinheadless.exe" up %*
exit /b %errorlevel%
