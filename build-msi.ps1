param(
    [string] $Version = '0.1.0',
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'artifacts'),
    [string] $Wix = 'wix'
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Version must be a Windows Installer version such as 0.1.0.' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
[void](New-Item -ItemType Directory -Path $output -Force)
$cliOutput = Join-Path $output 'cli'
$hostOutput = Join-Path $output 'host'
foreach ($project in @(@('bgdesk', $cliOutput), @('bgdeskw', $hostOutput))) {
    $compileOutput = Join-Path $output ("compile-" + $project[0])
    & dotnet publish (Join-Path $PSScriptRoot ("src\{0}\{0}.csproj" -f $project[0])) -c Release -r win-x64 `
        --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        "-p:OutputPath=$compileOutput\" -o $project[1]
    if ($LASTEXITCODE -ne 0) { throw "Publishing $($project[0]) failed with exit code $LASTEXITCODE." }
}
$msi = Join-Path $output "AgenticWinHeadless-$Version-x64.msi"
& $Wix build (Join-Path $PSScriptRoot 'installer\bgdesk.wxs') -arch x64 `
    -d "Version=$Version" -d "CliPath=$(Join-Path $cliOutput 'agenticwinheadless.exe')" `
    -d "HostPath=$(Join-Path $hostOutput 'bgdeskw.exe')" -o $msi
if ($LASTEXITCODE -ne 0) { throw "Building the MSI failed with exit code $LASTEXITCODE." }
Write-Output "Created $msi"
