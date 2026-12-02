param([Parameter(Mandatory=$true)][string] $PipeName, [Parameter(Mandatory=$true)][int] $TargetPid,
    [Parameter(Mandatory=$true)][long] $Handle, [Parameter(Mandatory=$true)][long] $Started)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WindowStreamNative {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
'@
$security = [System.IO.Pipes.PipeSecurity]::new()
$security.SetAccessRuleProtection($true, $false)
$sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
$security.AddAccessRule([System.IO.Pipes.PipeAccessRule]::new($sid, [System.IO.Pipes.PipeAccessRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow))
$pipe = [System.IO.Pipes.NamedPipeServerStream]::new($PipeName, [System.IO.Pipes.PipeDirection]::InOut, 1,
    [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::None, 4096, 4096, $security)
try {
    [Console]::Out.WriteLine('READY'); [Console]::Out.Flush()
    $pipe.WaitForConnection()
    $writer = [System.IO.BinaryWriter]::new($pipe)
    while ($pipe.ReadByte() -eq 1) {
        $process = Get-Process -Id $TargetPid
        [uint32] $owner = 0
        [void] [WindowStreamNative]::GetWindowThreadProcessId([IntPtr]$Handle, [ref] $owner)
        if ($owner -ne $TargetPid -or $process.StartTime.ToUniversalTime().Ticks -ne $Started) { throw 'Window or process identity changed.' }
        $rect = New-Object WindowStreamNative+Rect
        if (-not [WindowStreamNative]::GetWindowRect([IntPtr]$Handle, [ref] $rect)) { throw 'Window not available.' }
        $width = $rect.Right - $rect.Left; $height = $rect.Bottom - $rect.Top
        if ($width -le 0 -or $height -le 0 -or $width -gt 10000 -or $height -gt 10000) { throw 'Unsupported dimensions.' }
        $bitmap = [System.Drawing.Bitmap]::new($width, $height)
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $dc = $graphics.GetHdc()
            try { if (-not [WindowStreamNative]::PrintWindow([IntPtr]$Handle, $dc, 2)) { throw 'Capture failed.' } }
            finally { $graphics.ReleaseHdc($dc) }
            $stream = [System.IO.MemoryStream]::new()
            try { $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png); $data = $stream.ToArray() }
            finally { $stream.Dispose() }
            $writer.Write([int]$data.Length); $writer.Write($data); $writer.Flush()
        } finally { $graphics.Dispose(); $bitmap.Dispose() }
    }
} finally { $pipe.Dispose() }
