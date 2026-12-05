param(
    [string] $InstallDirectory = (Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'Programs\AgenticWinHeadless')
)
$ErrorActionPreference = 'Stop'
if (-not ('BgDeskUpdate.ProcessInspection' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'ProcessInspection.cs') }

function Read-AgentReply([IO.StreamReader] $reader, [IO.StreamWriter] $writer, [string] $request) {
    $writer.WriteLine($request)
    $pending = $reader.ReadLineAsync()
    if (-not $pending.Wait(3000)) { throw 'The background agent did not answer the preflight request.' }
    $line = $pending.GetAwaiter().GetResult()
    if (-not $line) { throw 'The background agent closed the preflight connection.' }
    $reply = $line | ConvertFrom-Json
    if (-not $reply.ok) { throw 'The background agent rejected the preflight request.' }
    return $reply
}

$install = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
$cli = Join-Path $install 'agenticwinheadless.exe'
if (-not [IO.File]::Exists($cli)) { throw 'The installed AgenticWinHeadless executable was not found.' }
$statusText = & $cli status
if ($LASTEXITCODE -ne 0) { throw 'The installed status command failed.' }
$status = $statusText | ConvertFrom-Json
if (-not $status.ready -or -not $status.hostAlive -or -not $status.agentReachable -or $null -eq $status.childSessionId) {
    throw 'The current background session is not ready; no update was attempted.'
}
$self = [Diagnostics.Process]::GetCurrentProcess()
$hostProcess = $null
$agentProcess = $null
$pipe = $null
$reader = $null
$writer = $null
try {
    if ([int]$status.host.parentSession -ne $self.SessionId -or [int]$status.childSessionId -eq $self.SessionId) {
        throw 'The current host and child session identities do not match this user session.'
    }
    $hostProcess = [Diagnostics.Process]::GetProcessById([int]$status.host.pid)
    if ($hostProcess.HasExited -or -not $hostProcess.Path -or $hostProcess.SessionId -ne $self.SessionId -or
        -not $hostProcess.ProcessName.StartsWith('bgdeskw', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The current host process identity could not be verified.'
    }
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'bgdesk-codex-agent', [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::CurrentUserOnly -bor [IO.Pipes.PipeOptions]::Asynchronous)
    $pipe.Connect(3000)
    $serverId = [uint32]0
    if (-not [BgDeskUpdate.ProcessInspection]::GetNamedPipeServerProcessId($pipe.SafePipeHandle, [ref]$serverId)) {
        throw "The agent pipe server identity could not be verified (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
    }
    $agentProcess = [Diagnostics.Process]::GetProcessById([int]$serverId)
    if ($agentProcess.HasExited -or -not $agentProcess.Path -or $agentProcess.SessionId -ne [int]$status.childSessionId -or
        -not $agentProcess.ProcessName.StartsWith('bgdeskw', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The pipe server is not the expected background agent.'
    }
    $reader = [IO.StreamReader]::new($pipe, [Text.UTF8Encoding]::new($false), $false, 1024, $true)
    $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 1024, $true)
    $writer.AutoFlush = $true; $writer.NewLine = "`n"
    $ping = Read-AgentReply $reader $writer '{"op":"ping"}'
    $layers = Read-AgentReply $reader $writer '{"op":"workplace.layers"}'
    if ([int]$ping.session -ne [int]$status.childSessionId) { throw 'The agent pipe changed sessions during preflight.' }

    $clients = @(
        Get-CimInstance -ClassName Win32_Process -Filter "Name LIKE 'agenticwinheadless%' OR Name LIKE 'bgdesk%'" |
            Where-Object { $_.SessionId -eq $self.SessionId } |
            ForEach-Object {
                if (-not $_.CommandLine) { throw "Cannot inspect the command line of potential client PID $($_.ProcessId)." }
                if ([BgDeskUpdate.ProcessInspection]::IsMcpCommandLine($_.CommandLine)) {
                    $process = [Diagnostics.Process]::GetProcessById([int]$_.ProcessId)
                    try {
                        if ($process.HasExited -or -not $process.Path) { throw 'A potential MCP client exited or its path is unavailable.' }
                        [pscustomobject]@{ pid = $process.Id; start = $process.StartTime.ToUniversalTime().Ticks; path = $process.Path }
                    }
                    finally { $process.Dispose() }
                }
            }
    )
    $areas = @($layers.layers | ForEach-Object { [pscustomobject]@{ key = $_.key; state = $_.state } })
    $report = [ordered]@{
        observedUtc = [DateTime]::UtcNow.ToString('o')
        parentSession = $self.SessionId
        childSession = [int]$status.childSessionId
        host = @{ pid = $hostProcess.Id; start = $hostProcess.StartTime.ToUniversalTime().Ticks; path = $hostProcess.Path; width = [int]$status.host.width; height = [int]$status.host.height }
        agent = @{ pid = $agentProcess.Id; start = $agentProcess.StartTime.ToUniversalTime().Ticks; path = $agentProcess.Path }
        clients = $clients
        areas = $areas
        note = 'Read-only snapshot; no work-area changes were requested.'
    }
    $report | ConvertTo-Json -Depth 6 -Compress
}
finally {
    if ($writer) { $writer.Dispose() }
    if ($reader) { $reader.Dispose() }
    if ($pipe) { $pipe.Dispose() }
    if ($agentProcess) { $agentProcess.Dispose() }
    if ($hostProcess) { $hostProcess.Dispose() }
    $self.Dispose()
}
