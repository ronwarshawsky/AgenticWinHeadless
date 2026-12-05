param(
    [Parameter(Mandatory = $true)] [string] $InstallDirectory,
    [Parameter(Mandatory = $true)] [string] $PublishedCli,
    [Parameter(Mandatory = $true)] [string] $PublishedHost,
    [Parameter(Mandatory = $true)] [string] $ControlRoot,
    [string] $CarryReconnectKeysFile
)
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'UpdateFileSwap.cs')

function Send-Agent([IO.StreamReader]$reader, [IO.StreamWriter]$writer, [object]$message, [int]$timeout = 10000) {
    $writer.WriteLine(($message | ConvertTo-Json -Depth 8 -Compress))
    $pending = $reader.ReadLineAsync()
    if (-not $pending.Wait($timeout)) { throw 'The existing background agent did not answer the update request.' }
    $line = $pending.GetAwaiter().GetResult()
    if (-not $line) { throw 'The existing background agent disconnected during the update.' }
    $reply = $line | ConvertFrom-Json
    if (-not $reply.ok) { throw ('The background agent rejected the update request: ' + $reply.error) }
    return $reply
}
function Open-ProcessIdentity([int]$id, [long]$ticks, [int]$session) {
    $p = [Diagnostics.Process]::GetProcessById($id)
    try {
        if ($p.HasExited -or $p.StartTime.ToUniversalTime().Ticks -ne $ticks -or $p.SessionId -ne $session) { throw 'A process identity changed during the update.' }
        $null = $p.Handle
        return $p
    } catch { $p.Dispose(); throw }
}
function Assert-NoWindowHandoffs([int]$session) {
    foreach ($p in @(Get-CimInstance -ClassName Win32_Process -Filter "Name LIKE 'bgdeskw%'" | Where-Object { $_.SessionId -eq $session })) {
        if (-not $p.CommandLine) { throw 'A potential window-handoff process could not be inspected.' }
        if ([BgDeskUpdate.ProcessInspection]::HasRole($p.CommandLine, 'window-source') -or
            [BgDeskUpdate.ProcessInspection]::HasRole($p.CommandLine, 'window-source-browser')) {
            throw 'An existing desktop-window handoff is active. Close its view before updating.'
        }
    }
}
function Wait-ForFile([string]$path, [Diagnostics.Process]$watched, [int]$seconds) {
    $until = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $until) {
        if ([IO.File]::Exists($path)) { return }
        $watched.Refresh(); if ($watched.HasExited) { throw 'A required update process exited unexpectedly.' }
        Start-Sleep -Milliseconds 100
    }
    throw 'Timed out waiting for the update helper.'
}

$install = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
$cli = Join-Path $install 'agenticwinheadless.exe'
$hostExe = Join-Path $install 'bgdeskw.exe'
if (-not [IO.File]::Exists($PublishedCli) -or -not [IO.File]::Exists($PublishedHost)) { throw 'The published executables are missing.' }
$snapshot = & (Join-Path $PSScriptRoot 'preflight.ps1') -InstallDirectory $install | ConvertFrom-Json
if (-not [string]::Equals([IO.Path]::GetFullPath($snapshot.host.path), $hostExe, [StringComparison]::OrdinalIgnoreCase)) { throw 'The running host is not the installation being updated.' }
if (-not [string]::Equals([IO.Path]::GetFullPath($snapshot.agent.path), $hostExe, [StringComparison]::OrdinalIgnoreCase)) { throw 'The running agent is not from the installation being updated.' }
if ($snapshot.host.width -le 0 -or $snapshot.host.height -le 0) { throw 'The current desktop dimensions are unavailable.' }
if ($snapshot.areas.Count -ge 12) { throw 'The update requires a temporary work-area slot; close one area and retry.' }
Assert-NoWindowHandoffs $snapshot.parentSession
$id = [guid]::NewGuid().ToString('N')
$control = Join-Path ([IO.Path]::GetFullPath($ControlRoot)) ('update-' + $id)
[IO.Directory]::CreateDirectory($control) | Out-Null
$tempArea = 'update-helper-' + $id
$stagedCli = Join-Path $install ('.update-' + $id + '-cli.exe')
$stagedHost = Join-Path $install ('.update-' + $id + '-host.exe')
$backupCli = Join-Path $install ('.update-' + $id + '-cli.backup')
$backupHost = Join-Path $install ('.update-' + $id + '-host.backup')
$self = [Diagnostics.Process]::GetCurrentProcess()
$hostProcess = $null; $agentProcess = $null; $newHost = $null; $helper = $null
$pipe = $null; $reader = $null; $writer = $null; $gate = $null
$gateOwned = $false; $hostStopped = $false; $agentStopped = $false; $helperStartedAgent = $false
$swappedCli = $false; $swappedHost = $false; $completed = $false; $areaKeys = @(); $controlled = @()
try {
    [IO.File]::Copy([IO.Path]::GetFullPath($PublishedCli), $stagedCli, $false)
    [IO.File]::Copy([IO.Path]::GetFullPath($PublishedHost), $stagedHost, $false)
    $hostProcess = Open-ProcessIdentity $snapshot.host.pid $snapshot.host.start $snapshot.parentSession
    $agentProcess = Open-ProcessIdentity $snapshot.agent.pid $snapshot.agent.start $snapshot.childSession
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'bgdesk-codex-agent', [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::CurrentUserOnly -bor [IO.Pipes.PipeOptions]::Asynchronous)
    $pipe.Connect(3000)
    $serverId = [uint32]0
    if (-not [BgDeskUpdate.ProcessInspection]::GetNamedPipeServerProcessId($pipe.SafePipeHandle, [ref]$serverId) -or $serverId -ne $agentProcess.Id) { throw 'The background agent changed during preflight.' }
    $reader = [IO.StreamReader]::new($pipe, [Text.UTF8Encoding]::new($false), $false, 1024, $true)
    $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 1024, $true)
    $writer.AutoFlush = $true; $writer.NewLine = "`n"
    $helperScript = Join-Path $PSScriptRoot 'start-agent-in-session.ps1'
    $args = '-NoLogo -NoProfile -NonInteractive -File "{0}" -ControlDirectory "{1}" -HostBinary "{2}" -ChildSessionId {3} -ParentSessionId {4} -CoordinatorPid {5} -CoordinatorStartTicks {6} -OldAgentPid {7} -OldAgentStartTicks {8}' -f $helperScript, $control, $hostExe, $snapshot.childSession, $snapshot.parentSession, $self.Id, $self.StartTime.ToUniversalTime().Ticks, $agentProcess.Id, $agentProcess.StartTime.ToUniversalTime().Ticks
    $null = Send-Agent $reader $writer @{ op = 'launch'; layer = $tempArea; command = (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'); args = $args } 20000
    Wait-ForFile (Join-Path $control 'helper.ready') $agentProcess 15
    $identity = [IO.File]::ReadAllText((Join-Path $control 'helper.ready')) | ConvertFrom-Json
    $helper = Open-ProcessIdentity $identity.pid $identity.start $snapshot.childSession

    $gate = [Threading.Mutex]::new($false, 'Local\bgdesk-desktop-lifecycle')
    try { $gateOwned = $gate.WaitOne(30000) } catch [Threading.AbandonedMutexException] { $gateOwned = $true }
    if (-not $gateOwned) { throw 'An agent did not finish starting its work area in time.' }
    Assert-NoWindowHandoffs $snapshot.parentSession
    $view = 'update-' + $id
    $current = Send-Agent $reader $writer @{ op = 'workplace.layers' }
    $areaKeys = @($current.layers | Where-Object { $_.key -ne $tempArea } | ForEach-Object { [string]$_.key })
    $reconnect = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($key in $areaKeys) { $null = $reconnect.Add($key) }
    $allReconnect = $false
    try {
        $pending = Send-Agent $reader $writer @{ op = 'workplace.reconnect-pending' }
        $allReconnect = [bool]$pending.all
        foreach ($key in @($pending.keys)) { if ($key) { $null = $reconnect.Add([string]$key) } }
    }
    catch { if ($_.Exception.Message -notmatch 'unknown op workplace\.reconnect-pending') { throw } }
    if ($CarryReconnectKeysFile) {
        $carryText = [IO.File]::ReadAllText([IO.Path]::GetFullPath($CarryReconnectKeysFile))
        if (-not $carryText.TrimStart().StartsWith('[')) { throw 'The carried reconnection snapshot is invalid.' }
        $carryKeys = ConvertFrom-Json -InputObject $carryText
        foreach ($key in $carryKeys) {
            if ($key -isnot [string] -or [string]::IsNullOrWhiteSpace($key)) { throw 'The carried reconnection snapshot is invalid.' }
            if ($key -eq '*') { $allReconnect = $true } else { $null = $reconnect.Add($key) }
        }
    }
    $reconnectKeys = if ($allReconnect) { @('*') } else { @($reconnect) }
    $reconnectJson = ConvertTo-Json -InputObject @($reconnectKeys) -Compress
    if ($reconnectJson.Length -gt 8192 -or $reconnectKeys.Count -gt 256) { throw 'Too many clients need reconnection; finish reconnecting them before updating again.' }
    $verifiedCleanup = $false
    try {
        $null = Send-Agent $reader $writer @{ op = 'workplace.manage'; action = 'update-capability-probe'; layer = $tempArea }
        throw 'The background agent unexpectedly accepted an invalid cleanup request.'
    }
    catch {
        if ($_.Exception.Message -match 'unknown area action') { $verifiedCleanup = $true }
        elseif ($_.Exception.Message -notmatch 'unknown op workplace\.manage') { throw }
    }
    foreach ($key in $areaKeys) {
        $take = Send-Agent $reader $writer @{ op = 'workplace.control'; action = 'take'; layer = $key; viewer = $view }
        if (-not $take.taken) { throw 'A work area is busy or controlled by another viewer; retry when it is idle.' }
        $controlled += $key
    }
    Assert-NoWindowHandoffs $snapshot.parentSession
    [IO.File]::WriteAllText((Join-Path $control 'reconnect-keys.json'), $reconnectJson)
    foreach ($key in $areaKeys) {
        if ($verifiedCleanup) { $null = Send-Agent $reader $writer @{ op = 'workplace.manage'; action = 'close'; layer = $key } 30000 }
        else { $null = Send-Agent $reader $writer @{ op = 'release'; layer = $key } 20000 }
    }
    $remaining = Send-Agent $reader $writer @{ op = 'workplace.layers' }
    if (@($remaining.layers | Where-Object { $_.key -ne $tempArea }).Count -ne 0) { throw 'A work area remained or appeared during cleanup.' }

    $agentProcess.Refresh(); $hostProcess.Refresh()
    if ($agentProcess.HasExited -or $hostProcess.HasExited) { throw 'The old host or agent exited unexpectedly.' }
    $agentProcess.Kill(); $agentStopped = $true; if (-not $agentProcess.WaitForExit(10000)) { throw 'The old agent did not stop.' }
    $hostProcess.Kill(); $hostStopped = $true; if (-not $hostProcess.WaitForExit(10000)) { throw 'The old host did not stop.' }
    [BgDeskUpdate.UpdateFileSwap]::Replace($hostExe, $stagedHost, $backupHost); $swappedHost = $true
    [BgDeskUpdate.UpdateFileSwap]::Replace($cli, $stagedCli, $backupCli); $swappedCli = $true
    $newHost = Start-Process -FilePath $hostExe -ArgumentList 'host', $snapshot.host.width, $snapshot.host.height -WindowStyle Hidden -PassThru
    $statePath = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'BgDesk-Codex/host.json'
    $until = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $until) {
        $newHost.Refresh(); if ($newHost.HasExited) { throw 'The updated host exited during startup.' }
        try { $state = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json; if ([int]$state.pid -eq $newHost.Id -and [int]$state.parentSession -eq $snapshot.parentSession) { break } } catch { }
        Start-Sleep -Milliseconds 100
    }
    if (-not $state -or [int]$state.pid -ne $newHost.Id) { throw 'The updated host did not publish its identity.' }
    $request = @{ pid = $newHost.Id; start = $newHost.StartTime.ToUniversalTime().Ticks } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText((Join-Path $control 'start.request.tmp'), $request)
    [IO.File]::Move((Join-Path $control 'start.request.tmp'), (Join-Path $control 'start.request'))
    Wait-ForFile (Join-Path $control 'agent.started') $newHost 30
    $helperStartedAgent = $true
    $until = [DateTime]::UtcNow.AddSeconds(60)
    do {
        Start-Sleep -Milliseconds 250
        try { $status = (& $cli status | ConvertFrom-Json) } catch { $status = $null }
    } while ((-not $status -or -not $status.ready -or [int]$status.childSessionId -ne $snapshot.childSession -or [int]$status.host.pid -ne $newHost.Id) -and [DateTime]::UtcNow -lt $until)
    if (-not $status -or -not $status.ready -or [int]$status.childSessionId -ne $snapshot.childSession -or [int]$status.host.pid -ne $newHost.Id) { throw 'The updated host and agent did not become ready in the original child session.' }
    foreach ($backup in @($backupHost, $backupCli)) {
        try { [IO.File]::Delete($backup) }
        catch { Write-Warning ('The previous executable is still in use or could not be removed: ' + $backup) }
    }
    $completed = $true
    Write-Output 'The updated host and agent are ready in the original child session.'
}
catch {
    $originalError = $_.Exception.Message
    $recovery = 'The previous host and agent were not stopped.'
    if ($agentStopped -or $hostStopped) {
        # Once a start request is visible the helper may already have launched the
        # agent, even if its acknowledgement has not reached disk yet.
        if ([IO.File]::Exists((Join-Path $control 'start.request'))) { $helperStartedAgent = $true }
        if ($helperStartedAgent) {
            $recovery = 'An agent-start request was issued, but its outcome or readiness was not verified. The update files and recovery information were retained; inspect the current status before retrying.'
        }
        else {
            try {
                if ($newHost) { $newHost.Refresh(); if (-not $newHost.HasExited) { $newHost.Kill(); if (-not $newHost.WaitForExit(10000)) { throw 'The replacement host did not stop for recovery.' } }; $newHost.Dispose(); $newHost = $null }
                if ($swappedCli) { [BgDeskUpdate.UpdateFileSwap]::Rollback($cli, $backupCli, (Join-Path $install ('.rollback-' + $id + '-cli.exe')), (Join-Path $install ('.rollback-' + $id + '-cli.displaced'))); $swappedCli = $false }
                if ($swappedHost) { [BgDeskUpdate.UpdateFileSwap]::Rollback($hostExe, $backupHost, (Join-Path $install ('.rollback-' + $id + '-host.exe')), (Join-Path $install ('.rollback-' + $id + '-host.displaced'))); $swappedHost = $false }
                if ($hostStopped) {
                    $newHost = Start-Process -FilePath $hostExe -ArgumentList 'host', $snapshot.host.width, $snapshot.host.height -WindowStyle Hidden -PassThru
                    $recoveryHost = $newHost
                } else { $recoveryHost = $hostProcess }
                if ($agentStopped) {
                    if (-not $helper) { throw 'The background-session recovery helper is unavailable.' }
                    $helper.Refresh(); if ($helper.HasExited) { throw 'The background-session recovery helper exited.' }
                    $statePath = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'BgDesk-Codex/host.json'
                    $until = [DateTime]::UtcNow.AddSeconds(30); $recoveredHostState = $false
                    while ([DateTime]::UtcNow -lt $until) {
                        $recoveryHost.Refresh(); if ($recoveryHost.HasExited) { throw 'The recovery host exited.' }
                        try { $state = [IO.File]::ReadAllText($statePath) | ConvertFrom-Json; $recoveredHostState = [int]$state.pid -eq $recoveryHost.Id -and [int]$state.parentSession -eq $snapshot.parentSession } catch { }
                        if ($recoveredHostState) { break }; Start-Sleep -Milliseconds 100
                    }
                    if (-not $recoveredHostState) { throw 'The recovery host did not publish its identity.' }
                    $requestPath = Join-Path $control 'start.request'
                    if ([IO.File]::Exists($requestPath)) { throw 'The agent-start request was already issued; automatic recovery cannot safely repeat it.' }
                    [IO.File]::WriteAllText(($requestPath + '.tmp'), (@{ pid = $recoveryHost.Id; start = $recoveryHost.StartTime.ToUniversalTime().Ticks } | ConvertTo-Json -Compress))
                    [IO.File]::Move(($requestPath + '.tmp'), $requestPath)
                    Wait-ForFile (Join-Path $control 'agent.started') $recoveryHost 30
                }
                $until = [DateTime]::UtcNow.AddSeconds(60); $restored = $false
                while ([DateTime]::UtcNow -lt $until) {
                    try { $status = & $cli status | ConvertFrom-Json; $restored = $status.ready -and [int]$status.childSessionId -eq $snapshot.childSession } catch { }
                    if ($restored) { break }; Start-Sleep -Milliseconds 250
                }
                if (-not $restored) { throw 'The restored host and agent did not become ready.' }
                $recovery = 'The previous host and agent were restored in the existing child session. Work areas already closed by the update remain closed.'
            }
            catch { $recovery = 'Automatic recovery was incomplete: ' + $_.Exception.Message + '. Update files and recovery information were retained.' }
        }
    }
    throw ($originalError + ' ' + $recovery)
}
finally {
    if (-not $agentStopped -and $writer -and $reader) {
        foreach ($key in $controlled) { try { $null = Send-Agent $reader $writer @{ op = 'workplace.control'; action = 'release'; layer = $key; viewer = ('update-' + $id) } } catch { } }
        try { $null = Send-Agent $reader $writer @{ op = 'release'; layer = $tempArea } } catch { }
    }
    if ($gateOwned) { $gate.ReleaseMutex() }; if ($gate) { $gate.Dispose() }
    if ($writer) { $writer.Dispose() }; if ($reader) { $reader.Dispose() }; if ($pipe) { $pipe.Dispose() }
    foreach ($p in @($helper, $newHost, $agentProcess, $hostProcess, $self)) { if ($p) { $p.Dispose() } }
    if ($completed) {
        try {
            foreach ($name in @('helper.ready', 'reconnect-keys.json', 'start.request', 'agent.started')) {
                [IO.File]::Delete((Join-Path $control $name))
            }
            [IO.Directory]::Delete($control)
        }
        catch { Write-Warning ('Update recovery files could not be removed: ' + $control) }
    }
}
