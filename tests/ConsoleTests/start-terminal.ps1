param([string] $FixturePath, [string] $InfoPath, [string] $ErrorPath)
try {
    $arguments = @('-w','new','new-tab','--title','BGDesk-ConPTY-Fixture','powershell.exe',
        '-NoProfile','-File',('"' + $FixturePath + '"'),'-InfoPath',('"' + $InfoPath + '"'))
    try {
        Start-Process -FilePath 'wt.exe' -ArgumentList $arguments | Out-Null
    } catch {
        # Activate the installed package in this child session when its execution alias is unavailable.
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
[ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
public class AppActivationManager { }
[ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAppActivationManager {
    void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId,
        [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
}
public static class TerminalActivator {
    public static uint Start(string args) {
        var manager = (IAppActivationManager)new AppActivationManager();
        uint pid;
        manager.ActivateApplication("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", args, 0, out pid);
        return pid;
    }
}
'@
        $activatedPid = [TerminalActivator]::Start(($arguments -join ' '))
    }
    Start-Sleep -Seconds 8
} catch {
    $package = Get-AppxPackage Microsoft.WindowsTerminal | Select-Object Name, PackageFamilyName, Status, InstallLocation | Format-List | Out-String
    Set-Content -LiteralPath $ErrorPath -Value ($_.Exception.Message + "`r`nPackage in child session: " + $package)
    Start-Sleep -Seconds 8
    exit 1
}
