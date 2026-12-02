#Requires -Version 7.0
param(
    [Parameter(Mandatory = $true)][string] $MsiPath,
    [Parameter(Mandatory = $true)][string] $TestDirectory
)
$ErrorActionPreference = 'Stop'
$msi = (Resolve-Path -LiteralPath $MsiPath).Path
$testDirectory = [IO.Path]::GetFullPath($TestDirectory)
if (Test-Path -LiteralPath $testDirectory) { throw 'The installer test directory must not already exist.' }
$marker = 'HKCU:\Software\Background Computer Use\Installer'
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Background Computer Use'
if ((Test-Path -LiteralPath $marker) -or (Test-Path -LiteralPath $menu)) {
    throw 'An existing installation or Start menu folder is present; refusing to replace it.'
}
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msi, 0)
$view = $database.OpenView('SELECT `Value` FROM `Property` WHERE `Property`=''ProductCode''')
$view.Execute()
$record = $view.Fetch()
if ($null -eq $record) { throw 'The MSI has no ProductCode.' }
$productCode = $record.StringData(1)
$view.Close()
if (Test-Path -LiteralPath ("HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$productCode")) {
    throw 'This product is already installed; refusing to replace it.'
}
function Invoke-Msi([string[]] $Arguments) {
    $process = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $Arguments -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(120000)) { throw "Windows Installer is still running (PID $($process.Id)); its state must be inspected before retrying." }
    if ($process.ExitCode -ne 0) { throw "Windows Installer exited with code $($process.ExitCode)." }
}
$installed = $false
try {
    Invoke-Msi @('/i', "`"$msi`"", '/qn', '/norestart', '/l*v', "`"$testDirectory-install.log`"", "INSTALLFOLDER=`"$testDirectory\`"")
    $installed = $true
    $cli = Join-Path $testDirectory 'bgdesk.exe'
    $hostExe = Join-Path $testDirectory 'bgdeskw.exe'
    if (-not (Test-Path -LiteralPath $cli) -or -not (Test-Path -LiteralPath $hostExe)) { throw 'The installed executables are missing.' }
    if (-not (Test-Path -LiteralPath (Join-Path $testDirectory 'LICENSE.txt'))) { throw 'The installed license is missing.' }
    if (-not (Test-Path -LiteralPath (Join-Path $menu 'Background Computer Use.lnk'))) { throw 'The Start menu shortcut is missing.' }
    $status = (& $cli status | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0 -or -not $status.ready -or -not $status.agentReachable) { throw 'The installed CLI did not report the live background session.' }
    $start = [Diagnostics.ProcessStartInfo]::new($cli)
    $start.ArgumentList.Add('mcp')
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true; $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"installer-smoke","version":"1"}}}')
        $reply = $process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult() | ConvertFrom-Json
        if ($reply.id -ne 1 -or $null -ne $reply.error) { throw 'The installed MCP server did not initialize.' }
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desktop_status","arguments":{}}}')
        $reply = $process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult() | ConvertFrom-Json
        if ($reply.id -ne 2 -or $reply.result.isError) { throw 'The installed MCP status call failed.' }
        $mcpStatus = $reply.result.content[0].text | ConvertFrom-Json
        if (-not $mcpStatus.ready -or $mcpStatus.childSessionId -ne $status.childSessionId) { throw 'The installed MCP did not reach the same background session.' }
    } finally {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(10000)) { $process.Kill(); throw 'The installed MCP process did not exit.' }
        $process.Dispose()
    }
} finally {
    if ($installed) { Invoke-Msi @('/x', $productCode, '/qn', '/norestart', '/l*v', "`"$testDirectory-uninstall.log`"") }
}
if ((Test-Path -LiteralPath $marker) -or (Test-Path -LiteralPath $menu) -or (Test-Path -LiteralPath $cli)) {
    throw 'Uninstall left the test product, shortcut, or executable behind.'
}
Write-Output 'MSI install, installed CLI and MCP status, and uninstall passed.'
