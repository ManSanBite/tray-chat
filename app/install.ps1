# Makes TrayChat start with Windows, lets the phone reach it, and starts it.
# "Install TrayChat.cmd" runs this. Run it again after an update or after moving the folder.
$ErrorActionPreference = 'Stop'
$powershell = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"

foreach ($place in 'Startup', 'Programs') {
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut("$([Environment]::GetFolderPath($place))\TrayChat.lnk")
    $link.TargetPath = "$env:WINDIR\System32\conhost.exe"   # --headless: no console window flashes at sign-in
    $link.Arguments = "--headless $powershell -NoProfile -ExecutionPolicy Bypass -File `"$PSScriptRoot\TrayChat.ps1`""
    $link.IconLocation = "$PSScriptRoot\TrayChat.ico"
    $link.Save()
}

# Opens one port, for this program, only to devices on your own network. This is what the admin prompt is for.
if (-not (Get-NetFirewallRule -DisplayName TrayChat -ErrorAction SilentlyContinue)) {
    try {
        Start-Process $powershell -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList "-NoProfile -Command New-NetFirewallRule -DisplayName TrayChat -Direction Inbound -Action Allow -Program $powershell -Protocol TCP -LocalPort 8765 -RemoteAddress LocalSubnet"
    } catch {
        'Without the admin prompt your phone may not reach the chat. Run Install TrayChat again to allow it.'
        pause
    }
}

# A copy that is already running would go on with the old code.
$old = Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object CommandLine -like '*\TrayChat.ps1*'
if ($old) {
    Stop-Process -Id $old.ProcessId -Force
    Wait-Process -Id $old.ProcessId -ErrorAction SilentlyContinue
}
Start-Process $link.FullName
