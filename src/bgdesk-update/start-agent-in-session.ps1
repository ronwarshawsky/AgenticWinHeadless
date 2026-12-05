param(
    [Parameter(Mandatory = $true)] [string] $ControlDirectory,
    [Parameter(Mandatory = $true)] [string] $HostBinary,
    [Parameter(Mandatory = $true)] [int] $ChildSessionId,
    [Parameter(Mandatory = $true)] [int] $ParentSessionId,
    [Parameter(Mandatory = $true)] [int] $CoordinatorPid,
    [Parameter(Mandatory = $true)] [long] $CoordinatorStartTicks,
    [Parameter(Mandatory = $true)] [int] $OldAgentPid,
    [Parameter(Mandatory = $true)] [long] $OldAgentStartTicks
)
$ErrorActionPreference = 'Stop'

function Open-VerifiedProcess([int] $processId, [long] $startTicks, [int] $sessionId) {
    $process = [Diagnostics.Process]::GetProcessById($processId)
    try {
        if ($process.HasExited -or $process.StartTime.ToUniversalTime().Ticks -ne $startTicks -or $process.SessionId -ne $sessionId) {
            throw 'A required process changed or is in another Windows session.'
        }
        $null = $process.Handle
        return $process
    }
    catch { $process.Dispose(); throw }
}
function Write-Signal([string] $directory, [string] $name, [string] $content) {
    $target = Join-Path $directory $name
    $temporary = $target + '.tmp'
    [IO.File]::WriteAllText($temporary, $content)
    [IO.File]::Move($temporary, $target)
}

$coordinator = $null
$oldAgent = $null
$hostProcess = $null
$startedAgent = $null
$control = [IO.Path]::GetFullPath($ControlDirectory)
try {
    $self = [Diagnostics.Process]::GetCurrentProcess()
    try {
        if ($ChildSessionId -eq $ParentSessionId -or $self.SessionId -ne $ChildSessionId) {
            throw 'The update helper is not in the expected background Windows session.'
        }
        $selfId = $self.Id
        $selfStart = $self.StartTime.ToUniversalTime().Ticks
    }
    finally { $self.Dispose() }
    if (-not [IO.Directory]::Exists($control)) { throw 'The update control directory is unavailable.' }
    $hostExe = [IO.Path]::GetFullPath($HostBinary)
    if (-not [string]::Equals([IO.Path]::GetFileName($hostExe), 'bgdeskw.exe', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The requested agent executable is not bgdeskw.exe.'
    }
    $coordinator = Open-VerifiedProcess $CoordinatorPid $CoordinatorStartTicks $ParentSessionId
    $oldAgent = Open-VerifiedProcess $OldAgentPid $OldAgentStartTicks $ChildSessionId
    if (-not $oldAgent.ProcessName.StartsWith('bgdeskw', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The existing background agent identity could not be verified.'
    }
    $ready = @{ pid = $selfId; start = $selfStart; session = $ChildSessionId } | ConvertTo-Json -Compress
    Write-Signal $control 'helper.ready' $ready

    $deadline = [DateTime]::UtcNow.AddMinutes(3)
    $requestPath = Join-Path $control 'start.request'
    while ([DateTime]::UtcNow -lt $deadline) {
        $coordinator.Refresh(); $oldAgent.Refresh()
        if ($coordinator.HasExited) { throw 'The update coordinator exited before the agent was started.' }
        if ($oldAgent.HasExited -and [IO.File]::Exists($requestPath)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $oldAgent.HasExited -or -not [IO.File]::Exists($requestPath)) { throw 'The update helper timed out waiting for the new host.' }
    $request = [IO.File]::ReadAllText($requestPath) | ConvertFrom-Json
    $hostProcess = Open-VerifiedProcess ([int]$request.pid) ([long]$request.start) $ParentSessionId
    if (-not $hostProcess.ProcessName.StartsWith('bgdeskw', [StringComparison]::OrdinalIgnoreCase)) { throw 'The new host identity could not be verified.' }
    $statePath = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'BgDesk-Codex\host.json'
    $state = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json
    if ([int]$state.pid -ne $hostProcess.Id -or [int]$state.parentSession -ne $ParentSessionId) {
        throw 'The host status does not identify the expected new host.'
    }
    $keys = [IO.File]::ReadAllText((Join-Path $control 'reconnect-keys.json'))
    if ([string]::IsNullOrWhiteSpace($keys) -or $keys.Length -gt 8192 -or -not $keys.TrimStart().StartsWith('[')) {
        throw 'The reconnection snapshot is invalid or too large.'
    }
    $null = ConvertFrom-Json -InputObject $keys
    $coordinator.Refresh(); $hostProcess.Refresh()
    if ($coordinator.HasExited -or $hostProcess.HasExited) { throw 'The coordinator or host exited before agent startup.' }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $hostExe
    $start.Arguments = 'agent'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.EnvironmentVariables['AGENTICWINHEADLESS_RECONNECT_KEYS'] = $keys
    $startedAgent = [Diagnostics.Process]::Start($start)
    if (-not $startedAgent) { throw 'The new background agent did not start.' }
    $started = @{ pid = $startedAgent.Id; start = $startedAgent.StartTime.ToUniversalTime().Ticks; session = $ChildSessionId } | ConvertTo-Json -Compress
    Write-Signal $control 'agent.started' $started
    exit 0
}
catch {
    if ([IO.Directory]::Exists($control)) {
        try { [IO.File]::WriteAllText((Join-Path $control 'helper.error'), $_.Exception.Message) } catch { }
    }
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
finally {
    foreach ($process in @($startedAgent, $hostProcess, $oldAgent, $coordinator)) { if ($process) { $process.Dispose() } }
}
