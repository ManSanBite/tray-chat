# TrayChat

Text and photo chat between your Windows PC and your phone, over your own Wi-Fi. The PC part is a small app by the clock. The phone part is a web page served by the PC, so there is nothing to install on the phone, no account and no cloud.

## Install

1. [Download the zip](https://github.com/ManSanBite/tray-chat/archive/refs/heads/main.zip).
2. Right-click it, choose **Properties**, tick **Unblock** and press **OK**. If you skip this, Windows can refuse to run what's inside.
3. Right-click it again, choose **Extract All** and pick a folder you will keep, such as Documents.
4. In that folder, double-click **Install TrayChat** and answer **Yes** to the admin prompt. It adds one firewall rule that lets devices on your own network reach the chat.

TrayChat now starts with Windows. If you move the folder, double-click **Install TrayChat** again.

## Pair your phone

The chat window shows an address and a 6-digit code. On the phone, on the same Wi-Fi, open the address in Chrome and enter the code. Use **Add to Home screen** in Chrome's menu to get back to it with one tap.

To pair another phone, right-click the icon by the clock and choose **Pair phone**. The old phone then loses access.

## Use it

| | On the PC | On the phone |
|---|---|---|
| Open the chat | Click the icon by the clock | Open the page |
| Send text | Enter. Shift+Enter makes a new line | Send |
| Send photos | Ctrl+V, or drag files onto the window | Photo |
| Copy a message | Click it | Tap it |
| Open a photo full size | Click it | Tap it |

Windows may hide the icon behind the **^** arrow. Drag it next to the clock to keep it in sight.

## Good to know

- Only the last 50 messages are kept. A photo's file is deleted together with its message, so save the ones you want to keep.
- The phone gets messages while the page is open. It can't notify you when it is closed.
- Both devices must be on the same network. There is no internet backup yet.
- Messages are not encrypted on their way through your network, so use it on Wi-Fi you trust. Only a paired phone can read or send.
- Photos can be up to 100 MB.
- Notifications on the PC say "Windows PowerShell", because the app runs inside it. Windows blocks homemade .exe files when Smart App Control is on, and this way you can leave it on.

## If the phone can't connect

- Check that both are on the same Wi-Fi. Guest networks usually keep devices apart.
- Turn off any VPN on the phone and the PC.
- Your router may have given the PC a new address. Right-click the icon, choose **Pair phone** and open the address it shows. To prevent this, reserve the PC's address in your router's settings.
- Double-click **Install TrayChat** again and answer **Yes** to the admin prompt.

## Remove it

Right-click the icon and choose **Exit**, then run this in PowerShell as administrator. The last line deletes your messages and photos.

```powershell
Remove-NetFirewallRule -DisplayName TrayChat
'Startup', 'Programs' | ForEach-Object { Remove-Item "$([Environment]::GetFolderPath($_))\TrayChat.lnk" }
Remove-Item "$env:LOCALAPPDATA\TrayChat" -Recurse
```

After that, delete the folder.

## The code

`app\TrayChat.ps1` compiles the C# files next to it in memory and runs them in Windows PowerShell 5.1, which comes with Windows. `Store.cs` keeps the messages, `Server.cs` serves the phone, `Window.cs` is the tray icon and the chat window, and `phone.html` is the phone page. `app\test.ps1` checks pairing, delivery, photos and restarts without touching your real chat.
