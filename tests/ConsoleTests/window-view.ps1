param([Parameter(Mandatory=$true)][string] $PipeName)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', $PipeName, [System.IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(10000)
$reader = [System.IO.BinaryReader]::new($pipe)
$form = [System.Windows.Forms.Form]::new()
$form.Text = 'Chrome read-only - connecting'; $form.Width = 1000; $form.Height = 700
$picture = [System.Windows.Forms.PictureBox]::new()
$picture.Dock = 'Fill'; $picture.SizeMode = 'Zoom'; $form.Controls.Add($picture)
$timer = [System.Windows.Forms.Timer]::new(); $timer.Interval = 1000
$refresh = {
    try {
        $pipe.WriteByte(1); $pipe.Flush()
        $length = $reader.ReadInt32()
        if ($length -le 0 -or $length -gt 30000000) { throw 'Invalid frame length.' }
        $bytes = $reader.ReadBytes($length)
        if ($bytes.Length -ne $length) { throw 'Truncated frame.' }
        $memory = [System.IO.MemoryStream]::new($bytes, $false)
        try { $source = [System.Drawing.Image]::FromStream($memory); $frame = [System.Drawing.Bitmap]::new($source); $source.Dispose() }
        finally { $memory.Dispose() }
        $old = $picture.Image; $picture.Image = $frame; if ($old) { $old.Dispose() }
        $form.Text = "Chrome read-only - live $($frame.Width)x$($frame.Height)"
    } catch { $timer.Stop(); $form.Text = 'Chrome read-only - unavailable' }
}
$timer.Add_Tick($refresh)
$form.Add_Shown({ & $refresh; $timer.Start() })
$form.Add_FormClosed({ $timer.Stop(); $timer.Dispose(); if ($picture.Image) { $picture.Image.Dispose() }; $pipe.Dispose() })
[void] $form.ShowDialog()
