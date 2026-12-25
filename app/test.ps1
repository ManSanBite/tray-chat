# Checks what would hurt if it broke: pairing, delivery, photos, the 50-message limit and restarts.
# Uses its own folder and a local-only port, so it never touches your real chat.
# With the address of a Firebase database it also checks the internet backup there, in a room of its own.
param([string]$Database)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing, System.Net.Http
Add-Type -Path "$PSScriptRoot\Store.cs", "$PSScriptRoot\Server.cs", "$PSScriptRoot\Relay.cs" -ReferencedAssemblies System.Drawing

$folder = Join-Path ([IO.Path]::GetTempPath()) "TrayChat-test-$PID"
$port = 18765
$page = [IO.File]::ReadAllBytes("$PSScriptRoot\phone.html")
$client = New-Object Net.Http.HttpClient(New-Object Net.Http.HttpClientHandler -Property @{ UseCookies = $false })

function Check($what, $ok) { if (-not $ok) { throw "FAILED: $what" }; "ok: $what" }

function Send($method, $path, $body, $key, $wait = 'ResponseContentRead') {
    $request = New-Object Net.Http.HttpRequestMessage($method, "http://127.0.0.1:$port$path")
    if ($key) { [void]$request.Headers.TryAddWithoutValidation('Cookie', "traychat=$key") }
    if ($body -is [string]) { $request.Content = New-Object Net.Http.StringContent($body) }
    elseif ($body) { $request.Content = New-Object Net.Http.ByteArrayContent(, $body) }
    $client.SendAsync($request, [Net.Http.HttpCompletionOption]$wait).Result
}

function Pair($code) {
    $reply = Send POST /pair $code
    if ($reply.IsSuccessStatusCode) { ($reply.Headers.GetValues('Set-Cookie') -split '[=;]')[1] }
}

function OpenEvents($key) { New-Object IO.StreamReader((Send GET /events $null $key ResponseHeadersRead).Content.ReadAsStreamAsync().Result) }

function NextMessage($events) {
    while ($true) {
        $line = $events.ReadLineAsync()
        if (-not $line.Wait(5000)) { throw 'FAILED: no message arrived within 5 seconds' }
        if ($line.Result -like 'data: {*') { return $line.Result.Substring(6) | ConvertFrom-Json }
    }
}

try {
    $store = New-Object TrayChat.Store $folder
    $server = New-Object TrayChat.Server $store, $folder, (New-Object Net.IPEndPoint([Net.IPAddress]::Loopback, $port)), $page
    $server.Start()
    Start-Sleep -Milliseconds 300

    Check 'page loads without pairing' ((Send GET /).StatusCode -eq 'OK')
    Check 'messages need pairing' ((Send GET /events).StatusCode -eq 'Unauthorized')
    Check 'sending needs pairing' ((Send POST /text 'x').StatusCode -eq 'Unauthorized' -and $store.After(0).Count -eq 0)
    Check 'no pairing while closed' (-not (Pair '000000'))
    $code = $server.OpenPairing()
    1..5 | ForEach-Object { [void](Pair 'wrong') }
    Check 'five wrong codes close pairing' (-not (Pair $code))
    $code = $server.OpenPairing()
    $key = Pair $code
    Check 'right code pairs' ($key.Length -eq 64)
    Check 'a code works once' (-not (Pair $code))

    $events = OpenEvents $key
    $tricky = "Quotes `" and \ and`nnew line, " + [char]0xE9 + [char]::ConvertFromUtf32(0x1F600) + ' <b>&amp;'
    [void](Send POST /text $tricky $key)
    $m = NextMessage $events
    Check 'phone text arrives unchanged' ($m.text -ceq $tricky -and $m.phone)
    $store.AddText($false, 'from the PC')
    $m = NextMessage $events
    Check 'PC text reaches the phone' ($m.text -ceq 'from the PC' -and -not $m.phone)
    Check 'too long is refused, not cut' ((Send POST /text ('x' * 20001) $key).StatusCode -eq 'BadRequest' -and $store.After(0).Count -eq 2)

    # A portrait phone photo: stored sideways, plus a tag that says so.
    $bitmap = New-Object Drawing.Bitmap 1200, 800
    $tag = [Runtime.Serialization.FormatterServices]::GetUninitializedObject([Drawing.Imaging.PropertyItem])
    $tag.Id = 0x112; $tag.Type = 3; $tag.Len = 2; $tag.Value = [byte[]](6, 0)
    $bitmap.SetPropertyItem($tag)
    $stream = New-Object IO.MemoryStream
    $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Jpeg)
    $photo = $stream.ToArray()
    [void](Send POST /photo $photo $key)
    $m = NextMessage $events
    Check 'photo thumbnail is small and upright' ($m.w -eq 320 -and $m.h -eq 480)
    $full = (Send GET "/photo/$($m.id)" $null $key).Content.ReadAsByteArrayAsync().Result
    Check 'full photo is byte for byte the original' ([Convert]::ToBase64String($full) -ceq [Convert]::ToBase64String($photo))
    Check 'photos need pairing' ((Send GET "/photo/$($m.id)").StatusCode -eq 'Unauthorized')
    Check 'a file that is not a photo is refused' ((Send POST /photo ([byte[]](77, 90, 1, 2)) $key).StatusCode -eq 'BadRequest' -and $store.After(0).Count -eq 3)

    1..60 | ForEach-Object { $store.AddText($false, "message $_") }
    Check 'only the last 50 are kept' ($store.After(0).Count -eq 50 -and $store.After(0)[49].Text -eq 'message 60')
    Check 'dropped photos leave the disk' (@(Get-ChildItem "$folder\photos").Count -eq 0)

    $again = New-Object TrayChat.Store $folder
    Check 'messages survive a restart' ((($again.After(0) | ForEach-Object Text) -join '|') -ceq (($store.After(0) | ForEach-Object Text) -join '|'))
    Check 'pairing survives a restart' (New-Object TrayChat.Server $again, $folder, (New-Object Net.IPEndPoint([Net.IPAddress]::Loopback, 1)), $page).Paired
    $newKey = Pair $server.OpenPairing()
    Check 'pairing again locks out the old phone' ((Send GET /events $null $key).StatusCode -eq 'Unauthorized' -and (Send GET "/photo/1" $null $newKey).StatusCode -eq 'NotFound')

    # phone.html sealed this text with this secret, so it shows that the two halves still agree.
    $relay = New-Object TrayChat.Relay 'http://127.0.0.1:1 AwoRGB8mLTQ7QklQV15lbHN6gYiPlp2kq7K5wMfO1dw', $store, $null, $null
    $byPhone = 'SNZMoHN8tbjIs0T4lZsItg.jqtoehbYnFSFJo7va3IrpCyHFP89AKLcp-i6XIlyewY.LRqRAVWxUJu0Xu9anA8_xqMTf6YjHeW-M2TMuhiS8Is'
    Check 'the PC opens what the phone sealed' ($relay.Open('in/1', $byPhone) -ceq ('Sealed by the phone ' + [char]0xE9 + ' ' + [char]::ConvertFromUtf32(0x1F600)))
    Check 'but not when it was moved or changed' ($null -eq $relay.Open('in/2', $byPhone) -and $null -eq $relay.Open('in/1', $byPhone.Replace('jqto', 'jqtp')))
    Check 'the PC opens what it sealed itself' ($relay.Open('m/1', $relay.Seal('m/1', $tricky)) -ceq $tricky)

    if ($Database) {
        function Stored($path) { Invoke-RestMethod "$room$path.json" } # the word null when there is nothing
        function Until($test) { foreach ($try in 1..100) { if (& $test) { return $true }; Start-Sleep -Milliseconds 100 }; $false }
        [TrayChat.Relay]::Check($Database)
        $server.UseBackup($Database)
        $room = [TrayChat.Relay].GetField('room', 'NonPublic, Instance').GetValue($server.Backup)
        Check 'the PC connects to the database' (Until { $server.Backup.Connected })
        [void](Invoke-RestMethod "$room/in/1.json" -Method Put -Body "`"$($server.Backup.Seal('in/1', $tricky))`"")
        Check 'a text left there by the phone arrives' (Until { $store.After(0)[-1].Text -ceq $tricky })
        $id = $store.After(0)[-1].Id
        Check 'and moves from waiting to sent' ((Until { (Stored "/m/$id") -ne 'null' }) -and (Stored '/in') -eq 'null')
        $server.UseBackup('')
        Check 'turning the backup off empties the database' (Until { (Stored '') -eq 'null' })
    } else { 'skipped: the internet backup itself. Add -Database and the address of a Firebase database to check it.' }

    [IO.File]::WriteAllBytes("$folder\chat.dat", [byte[]](9, 9, 9, 9, 9))
    Check 'a damaged chat file is set aside, not deleted' ((New-Object TrayChat.Store $folder).After(0).Count -eq 0 -and (Test-Path "$folder-damaged-*\chat.dat"))
    'All checks passed.'
} finally {
    if ($room) { [void](Invoke-RestMethod "$room.json" -Method Delete) }
    Remove-Item "$folder*" -Recurse -Force -ErrorAction SilentlyContinue
}
