@echo off
setlocal
pushd "%~dp0" || exit /b 1

set "BGDESK_INSTALL_DIR=%LOCALAPPDATA%\Programs\AgenticWinHeadless"
for /f "usebackq delims=" %%I in (`powershell.exe -NoProfile -Command "$p = (Get-ItemProperty -LiteralPath 'HKCU:\Software\AgenticWinHeadless\Installer' -Name InstallDir -ErrorAction SilentlyContinue).InstallDir; if ($p) { $p }"`) do set "BGDESK_INSTALL_DIR=%%I"
set "BGDESK_PUBLISH=%~dp0artifacts\deploy"

echo Publishing release executables...
dotnet publish "%~dp0src\bgdesk\bgdesk.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:OutputPath=%BGDESK_PUBLISH%\compile-cli" -o "%BGDESK_PUBLISH%\cli"
if errorlevel 1 goto :failed
dotnet publish "%~dp0src\bgdeskw\bgdeskw.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:OutputPath=%BGDESK_PUBLISH%\compile-host" -o "%BGDESK_PUBLISH%\host"
if errorlevel 1 goto :failed
if not exist "%BGDESK_PUBLISH%\cli\agenticwinheadless.exe" goto :failed
if not exist "%BGDESK_PUBLISH%\host\bgdeskw.exe" goto :failed

echo Checking for running BgDesk components...
powershell.exe -NoProfile -Command "try { $dir = [IO.Path]::GetFullPath($env:BGDESK_INSTALL_DIR).TrimEnd('\'); foreach ($p in @(Get-Process -Name 'agenticwinheadless*','bgdeskw*' -ErrorAction SilentlyContinue)) { $path = $p.Path; if (-not $path) { throw ('Cannot determine executable path for PID ' + $p.Id) }; if ($p.ProcessName.StartsWith('bgdeskw', [StringComparison]::OrdinalIgnoreCase) -or [string]::Equals([IO.Path]::GetDirectoryName($path).TrimEnd('\'), $dir, [StringComparison]::OrdinalIgnoreCase)) { exit 2 } } } catch { Write-Error $_; exit 1 }"
if errorlevel 2 goto :liveupdate
if errorlevel 1 goto :failed

if not exist "%BGDESK_INSTALL_DIR%\" mkdir "%BGDESK_INSTALL_DIR%"
if errorlevel 1 goto :failed
copy /y "%BGDESK_PUBLISH%\cli\agenticwinheadless.exe" "%BGDESK_INSTALL_DIR%\agenticwinheadless.exe" >nul
if errorlevel 1 goto :failed
copy /y "%BGDESK_PUBLISH%\host\bgdeskw.exe" "%BGDESK_INSTALL_DIR%\bgdeskw.exe" >nul
if errorlevel 1 goto :failed
fc /b "%BGDESK_PUBLISH%\cli\agenticwinheadless.exe" "%BGDESK_INSTALL_DIR%\agenticwinheadless.exe" >nul
if errorlevel 1 goto :failed
fc /b "%BGDESK_PUBLISH%\host\bgdeskw.exe" "%BGDESK_INSTALL_DIR%\bgdeskw.exe" >nul
if errorlevel 1 goto :failed
:assets
if not exist "%BGDESK_INSTALL_DIR%\browser-extension\" mkdir "%BGDESK_INSTALL_DIR%\browser-extension"
if errorlevel 1 goto :failed
copy /y "%~dp0browser-extension\manifest.json" "%BGDESK_INSTALL_DIR%\browser-extension\manifest.json" >nul
if errorlevel 1 goto :failed
copy /y "%~dp0browser-extension\worker.js" "%BGDESK_INSTALL_DIR%\browser-extension\worker.js" >nul
if errorlevel 1 goto :failed
copy /y "%~dp0browser-extension\NOTEPAD-MANAGER-LICENSE.txt" "%BGDESK_INSTALL_DIR%\browser-extension\NOTEPAD-MANAGER-LICENSE.txt" >nul
if errorlevel 1 goto :failed
copy /y "%~dp0browser-extension\native-host.json" "%BGDESK_INSTALL_DIR%\native-host.json" >nul
if errorlevel 1 goto :failed
reg add "HKCU\Software\Google\Chrome\NativeMessagingHosts\com.agenticwinheadless.browser_bridge" /ve /t REG_SZ /d "%BGDESK_INSTALL_DIR%\native-host.json" /f >nul
if errorlevel 1 goto :failed
reg add "HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.agenticwinheadless.browser_bridge" /ve /t REG_SZ /d "%BGDESK_INSTALL_DIR%\native-host.json" /f >nul
if errorlevel 1 goto :failed

echo Starting AgenticWinHeadless...
"%BGDESK_INSTALL_DIR%\agenticwinheadless.exe" up
if errorlevel 1 goto :failed
popd
exit /b 0

:liveupdate
echo Updating the running background session in place...
powershell.exe -NoProfile -File "%~dp0src\bgdesk-update\update.ps1" -InstallDirectory "%BGDESK_INSTALL_DIR%" -PublishedCli "%BGDESK_PUBLISH%\cli\agenticwinheadless.exe" -PublishedHost "%BGDESK_PUBLISH%\host\bgdeskw.exe" -ControlRoot "%BGDESK_PUBLISH%\control"
if errorlevel 1 goto :livefailed
goto :assets

:livefailed
echo Live update did not complete. Check the error above and the reported recovery status before retrying.
popd
exit /b 1

:failed
echo Deployment failed; the desktop may be stopped or only partly updated. Rerun deployment after resolving the error.
popd
exit /b 1
