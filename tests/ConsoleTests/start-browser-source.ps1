param([string] $Exe, [int] $TargetPid, [long] $Handle, [string] $PipeName, [int] $HostPid,
    [long] $TabId, [long] $WindowId, [string] $Url, [string] $ResultPath)
$ErrorActionPreference = 'Stop'
$target = Get-Process -Id $TargetPid
$start = $target.StartTime.ToUniversalTime().Ticks
$psi = [Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $Exe
$psi.Arguments = "window-source-browser $TargetPid $start $Handle $PipeName"
$psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.RedirectStandardInput = $true
$process = [Diagnostics.Process]::Start($psi)
[IO.File]::WriteAllText("$ResultPath.pid", $process.Id.ToString())
$identity = @{ host_pid = $HostPid; tab_id = $TabId; window_id = $WindowId; url = $Url } | ConvertTo-Json -Compress
$process.StandardInput.WriteLine($identity); $process.StandardInput.Close()
if (-not $process.WaitForExit(60000)) { $process.Kill(); throw 'Source helper did not exit.' }
[IO.File]::WriteAllText($ResultPath, $process.ExitCode.ToString())
exit $process.ExitCode
