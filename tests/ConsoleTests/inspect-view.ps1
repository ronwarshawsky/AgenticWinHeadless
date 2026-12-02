param([int] $ViewerPid, [string] $OutputPath)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class ViewerInspection {
    public delegate bool Callback(IntPtr hwnd, IntPtr state);
    [DllImport("user32.dll")] public static extern bool EnumWindows(Callback callback, IntPtr state);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, Callback callback, IntPtr state);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern IntPtr GetText(IntPtr hwnd, uint msg, IntPtr max, StringBuilder text, uint flags, uint timeout, out IntPtr result);
}
'@
Add-Type -AssemblyName System.Windows.Forms
$form = New-Object System.Windows.Forms.Form
$form.Text = 'BgDesk console view test inspector'
$form.Width = 400
$form.Height = 120
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 250
$start = [DateTime]::UtcNow
$timer.Add_Tick({
    $script:targetWindow = [IntPtr]::Zero
    $topCallback = [ViewerInspection+Callback]{ param($hwnd,$state)
        [uint32] $owner = 0
        [void][ViewerInspection]::GetWindowThreadProcessId($hwnd,[ref]$owner)
        if ($owner -eq $ViewerPid -and [ViewerInspection]::IsWindowVisible($hwnd)) { $script:targetWindow = $hwnd; return $false }
        return $true
    }
    [void][ViewerInspection]::EnumWindows($topCallback,[IntPtr]::Zero)
    $script:matches = $false
    $script:separateRows = $false
    if ($script:targetWindow -ne [IntPtr]::Zero) {
        $childCallback = [ViewerInspection+Callback]{ param($hwnd,$state)
            $name = New-Object System.Text.StringBuilder 256
            [void][ViewerInspection]::GetClassName($hwnd,$name,$name.Capacity)
            if ($name.ToString() -match 'EDIT') {
                $text = New-Object System.Text.StringBuilder 200000
                $out = [IntPtr]::Zero
                [void][ViewerInspection]::GetText($hwnd,13,[IntPtr]$text.Capacity,$text,2,2000,[ref]$out)
                $value = $text.ToString()
                $first = $value.IndexOf('BGDESK_INITIAL_783493')
                $second = $value.IndexOf('BGDESK_UPDATED_783493')
                if ($first -ge 0 -and $second -gt $first) {
                    $script:matches = $true
                    $script:separateRows = $value.Substring($first,$second-$first).Contains("`r`n")
                    return $false
                }
            }
            return $true
        }
        [void][ViewerInspection]::EnumChildWindows($script:targetWindow,$childCallback,[IntPtr]::Zero)
    }
    if ($script:matches -or ([DateTime]::UtcNow - $start).TotalSeconds -gt 30) {
        $rect = New-Object ViewerInspection+Rect
        if ($script:targetWindow -ne [IntPtr]::Zero) { [void][ViewerInspection]::GetWindowRect($script:targetWindow,[ref]$rect) }
        @{ matched=$script:matches; separateRows=$script:separateRows; windowFound=($script:targetWindow -ne [IntPtr]::Zero); visible=[ViewerInspection]::IsWindowVisible($script:targetWindow); rect=@($rect.Left,$rect.Top,$rect.Right,$rect.Bottom) } | ConvertTo-Json -Compress | Set-Content -LiteralPath $OutputPath
        $timer.Stop()
        $form.Close()
    }
})
$form.Add_Shown({ $timer.Start() })
[System.Windows.Forms.Application]::Run($form)
