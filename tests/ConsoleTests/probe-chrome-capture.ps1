param([switch] $Image)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class CaptureProbe {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    delegate bool EnumWindow(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindow callback, IntPtr param);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    public static IntPtr FindGitHub(uint wantedPid) {
        IntPtr result = IntPtr.Zero;
        EnumWindows((hwnd, unused) => {
            uint pid; GetWindowThreadProcessId(hwnd, out pid);
            if (pid != wantedPid || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            var text = new StringBuilder(1024); GetWindowText(hwnd, text, text.Capacity);
            if (text.ToString().IndexOf("github", StringComparison.OrdinalIgnoreCase) < 0) return true;
            result = hwnd; return false;
        }, IntPtr.Zero);
        return result;
    }
}
'@
$chrome = Get-Process chrome | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $chrome) { throw 'No existing Chrome window was found.' }
$window = [CaptureProbe]::FindGitHub($chrome.Id)
if ($window -eq [IntPtr]::Zero) { $window = $chrome.MainWindowHandle }
$rect = New-Object CaptureProbe+Rect
if (-not [CaptureProbe]::GetWindowRect($window, [ref] $rect)) { throw 'GetWindowRect failed.' }
$width = $rect.Right - $rect.Left
$height = $rect.Bottom - $rect.Top
if ($width -le 0 -or $height -le 0 -or $width -gt 10000 -or $height -gt 10000) { throw 'Unsupported window dimensions.' }
$bitmap = New-Object System.Drawing.Bitmap($width, $height)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
try {
    $dc = $graphics.GetHdc()
    try { $success = [CaptureProbe]::PrintWindow($window, $dc, 2) }
    finally { $graphics.ReleaseHdc($dc) }
    $colors = [System.Collections.Generic.HashSet[int]]::new()
    for ($y = 0; $y -lt $height; $y += [Math]::Max(1, [int]($height / 30))) {
        for ($x = 0; $x -lt $width; $x += [Math]::Max(1, [int]($width / 40))) {
            [void] $colors.Add($bitmap.GetPixel($x, $y).ToArgb())
        }
    }
    if ($Image) {
        if (-not $success) { throw 'PrintWindow failed.' }
        $stream = [System.IO.MemoryStream]::new()
        try { $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png); [Convert]::ToBase64String($stream.ToArray()) }
        finally { $stream.Dispose() }
    } else {
        [pscustomobject]@{ Pid = $chrome.Id; WindowHandle = $window.ToInt64(); Session = $chrome.SessionId; Minimized = [CaptureProbe]::IsIconic($window);
            Width = $width; Height = $height; PrintWindowSucceeded = $success; SampledColors = $colors.Count } | ConvertTo-Json -Compress
    }
} finally { $graphics.Dispose(); $bitmap.Dispose() }
