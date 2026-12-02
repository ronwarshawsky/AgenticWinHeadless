param([Parameter(Mandatory=$true)][string] $InfoPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System.Windows.Forms;
public sealed class UnactivatedTestForm : Form {
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000; return p; } }
}
'@ -ReferencedAssemblies System.Windows.Forms
$form = [UnactivatedTestForm]::new()
$form.Text = 'BgDesk disposable native fixture'
$form.StartPosition = 'Manual'
$form.Location = [System.Drawing.Point]::new([System.Windows.Forms.SystemInformation]::VirtualScreen.Left - 3000, 0)
$form.Size = [System.Drawing.Size]::new(600, 400)
$edit = [System.Windows.Forms.TextBox]::new()
$edit.Multiline = $true; $edit.Dock = 'Fill'; $form.Controls.Add($edit)
$form.Add_Shown({ [IO.File]::WriteAllText($InfoPath, ('{"window":' + $form.Handle.ToInt64() + ',"edit":' + $edit.Handle.ToInt64() + '}')) })
[System.Windows.Forms.Application]::Run($form)
