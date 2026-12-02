$ErrorActionPreference = 'Stop'
if (-not $env:BGDESK_TEST_EXE) { $env:BGDESK_TEST_EXE = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'target\bgdesk-console-output\bgdesk.exe' }
dotnet test (Join-Path $PSScriptRoot 'ConsoleTests.csproj') --no-restore --filter 'FullyQualifiedName~ExistingChromeWindowCanBeViewedInBackgroundWithoutMovingIt' --logger 'console;verbosity=normal'
exit $LASTEXITCODE
