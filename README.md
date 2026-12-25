# TrayChat

Text and photo chat between your Windows PC and your phone, over your own Wi-Fi. The PC part is a small app by the clock. The phone part is a web page served by the PC, so there is nothing to install on the phone, no account and no cloud.

If you want it away from home too, add a free Firebase database of your own as [internet backup](#use-it-away-from-home).

## Install

1. [Download the zip](https://github.com/ManSanBite/tray-chat/archive/refs/heads/main.zip).
2. Right-click it, choose **Properties**, tick **Unblock** and press **OK**. If you skip this, Windows can refuse to run what's inside.
3. Right-click it again, choose **Extract All** and pick a folder you will keep, such as Documents.
4. In that folder, double-click **Install TrayChat** and answer **Yes** to the admin prompt. It adds one firewall rule that lets devices on your own network reach the chat.

TrayChat now starts with Windows. If you move the folder, double-click **Install TrayChat** again.

To update, do the same steps with a new download. Your messages and your paired phone stay.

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

## Use it away from home

This is optional. Texts can then also travel through a Firebase database that belongs to you. They are sealed first, so only your PC and your phone can read them. Photos stay on your Wi-Fi.

Make the database once. Google's free Spark plan is enough and needs no payment card.

1. Open the [Firebase console](https://console.firebase.google.com), sign in with a Google account and create a project. It doesn't need Gemini or Google Analytics. Make the project ID hard to guess, for example `tray-chat-` and some random letters.
2. Open **Realtime Database** and press **Create Database**. Choose the location closest to you, then **locked mode**.
3. On the **Rules** tab, replace everything with this line and press **Publish**:

   ```json
   {"rules": {"$room": {".read": "$room.length == 43", ".write": "$room.length == 43"}}}
   ```

4. On the **Data** tab, copy the address that starts with `https://`. Keep it to yourself.

Then connect the two sides:

1. On the PC, right-click the icon by the clock and choose **Internet backup**. It takes the address you just copied.
2. On the phone, on your home Wi-Fi, reload the chat page and tap **Use it away from home**.
3. When Chrome asks whether the new page may use your local network, allow it. That way the page still talks straight to the PC when you are home, and photos work.
4. Use **Add to Home screen** in Chrome's menu and open the chat from there from now on.

A text you send while the PC is off waits in the database and arrives when the PC starts. To turn the backup off, choose **Internet backup** again.

## Good to know

- Only the last 50 messages are kept. A photo's file is deleted together with its message, so save the ones you want to keep.
- The phone gets messages while the page is open. It can't notify you when it is closed.
- Without the internet backup, both devices must be on the same network.
- Messages are not encrypted on their way through your own network, so use it on Wi-Fi you trust. Only a paired phone can read or send.
- With the internet backup, Google can see when you send something and how long it is, but not what it says.
- Pairing another phone also cuts the old one off from the internet backup. Tap **Use it away from home** on the new phone.
- Photos can be up to 100 MB.
- Notifications on the PC say "Windows PowerShell", because the app runs inside it. Windows blocks homemade .exe files when Smart App Control is on, and this way you can leave it on.

## If the phone can't connect

- Check that both are on the same Wi-Fi. Guest networks usually keep devices apart.
- Turn off any VPN on the phone and the PC.
- Your router may have given the PC a new address. Right-click the icon, choose **Pair phone** and open the address it shows. To prevent this, reserve the PC's address in your router's settings.
- Double-click **Install TrayChat** again and answer **Yes** to the admin prompt.
- If the page says "Connected over the internet" while you are home, Chrome may not use your local network. Allow it for this page in Chrome's site settings.

## Remove it

If you use the internet backup, turn it off first, which also empties the database. Then delete the project in the Firebase console.

Right-click the icon and choose **Exit**, then run this in PowerShell as administrator. The last line deletes your messages and photos.

```powershell
Remove-NetFirewallRule -DisplayName TrayChat
'Startup', 'Programs' | ForEach-Object { Remove-Item "$([Environment]::GetFolderPath($_))\TrayChat.lnk" }
Remove-Item "$env:LOCALAPPDATA\TrayChat" -Recurse
```

After that, delete the folder.

## The code

`app\TrayChat.ps1` compiles the C# files next to it in memory and runs them in Windows PowerShell 5.1, which comes with Windows. `Store.cs` keeps the messages, `Server.cs` serves the phone, `Relay.cs` is the internet backup, `Window.cs` is the tray icon and the chat window, and `phone.html` is the phone page. `app\test.ps1` checks pairing, delivery, photos and restarts without touching your real chat.

The page for away from home is the same `phone.html`, served by GitHub Pages from this repository. It holds no messages and no keys; those only go to your own phone. If you fork this, change `INTERNET_COPY` in it to your own address.
