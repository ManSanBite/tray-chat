# Compiles the C# next to this file in memory and runs it inside Windows PowerShell,
# because Smart App Control blocks a homemade .exe.
param([string]$Data = "$env:LOCALAPPDATA\TrayChat", [Net.IPAddress]$Address = '0.0.0.0', [int]$Port = 8765)

Add-Type -AssemblyName System.Windows.Forms
try {
    Add-Type -Path "$PSScriptRoot\Store.cs", "$PSScriptRoot\Server.cs", "$PSScriptRoot\Relay.cs", "$PSScriptRoot\Window.cs" -ReferencedAssemblies System.Windows.Forms, System.Drawing -ErrorAction Stop
    [TrayChat.Program]::Run($PSScriptRoot, $Data, $Address, $Port)
} catch {
    [void][Windows.Forms.MessageBox]::Show("$_", 'TrayChat stopped')
}
