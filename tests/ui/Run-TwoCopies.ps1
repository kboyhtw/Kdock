# Test-only walk-through with two local copies (own data folders, ports 23401/23402, no server). Never touches the real Lookit.
# Drives the windows through UI Automation only (no mouse, no keyboard). Run once per theme.
param([Parameter(Mandatory)][string]$Scratch, [ValidateSet('Dark', 'Light')][string]$Theme = 'Dark', [string]$Exe)
. "$PSScriptRoot\UiTools.ps1"
$ErrorActionPreference = 'Stop'
if (-not $Exe) { $Exe = "$Scratch\art-ui\bin\Kdock.App\debug\Kdock.App.exe" }
$t = $Theme.ToLower()
$shots = "$Scratch\shots-pc"; New-Item -ItemType Directory -Force $shots | Out-Null
$script:log = @(); $script:fail = 0
function Step($s) { $script:log += $s; Write-Host $s }
function Check($ok, $what) { if ($ok) { Step "PASS  $what" } else { $script:fail++; Step "FAIL  $what" } }
function Start-Copy($n, $port) {
  $d = "$Scratch\run\$n"; New-Item -ItemType Directory -Force $d | Out-Null
  if (-not (Test-Path "$d\settings.json")) { '{"theme":"' + $Theme + '"}' | Set-Content "$d\settings.json" }
  Start-Process $Exe -ArgumentList '--data', $d, '--port', $port -PassThru
}
function Open-People($p) { $null = Wait-Win $p.Id 'Lookit' 15; Start-Sleep 2; Invoke-El (Find-Id (Get-Win $p.Id 'Lookit') 'PeopleButton'); Wait-Win $p.Id 'People' }
function Connect-To($pa, $port) { if (-not $pa) { throw "Connect-To: no People window" }; if (-not (Find-Id $pa "NewChatBox")) { throw "Connect-To: no NewChatBox" }; Set-Text (Find-Id $pa 'NewChatBox') "127.0.0.1:$port"; Invoke-El (Find-Name $pa 'Connect') }
function Press($p, $title, $name, $wait = 10) { Write-Host "press $name in $title"; $w = Wait-Win $p.Id $title $wait; if (-not $w) { throw "no window $title" }; Start-Sleep -Milliseconds 800; Invoke-El (Find-Name $w $name) }
function Asked($p, $pattern, $wait = 5) { [bool](Wait-Win $p.Id $pattern $wait) }
function Has-Text($w, $text) { if (-not $w) { return $false }; [bool](Get-Texts $w | Where-Object { $_ -like "*$text*" }) }
function Shot($w, $name) { Start-Sleep -Milliseconds 800; Save-Shot $w "$shots\$name-$t.png" }

Remove-Item -Recurse -Force "$Scratch\run\A", "$Scratch\run\B" -ErrorAction SilentlyContinue
$A = Start-Copy 'A' 23401; $B = Start-Copy 'B' 23402
try {
  $pa = Open-People $A; $pb = Open-People $B
  Shot $pa '01-device-list-empty'
  Connect-To $pa 23402
  Shot (Wait-Win $B.Id 'New device*') '02-question-first-contact'; Shot (Wait-Win $A.Id 'Waiting*') '03-waiting'
  Press $B 'New device*' 'Deny'
  Start-Sleep 2; $pa = Get-Win $A.Id 'People'; Shot $pa '04-ending-not-allowed'
  Check (Has-Text $pa 'said no') 'Deny shows a "not allowed" ending on the caller'
  # B is silent for 5 minutes after a Deny (by design); restart B so the walk-through can go on.
  Stop-Process -Id $B.Id; Start-Sleep 2; $B = Start-Copy 'B' 23402; $pb = Open-People $B
  Invoke-El (Find-Name $pa 'Dismiss')
  Connect-To $pa 23402; Press $B 'New device*' 'Allow once'
  Start-Sleep 2
  Shot (Wait-Win $B.Id '*is connected') '05-notice-connected'
  $n = Wait-Win $B.Id 'Save a name*'; Shot $n '06-save-name'
  $edit = $n.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)))
  Set-Text $edit 'Test Laptop'; Start-Sleep -Milliseconds 700; Invoke-El (Find-Name $n 'Save'); Start-Sleep 2
  Invoke-El (Find-Name (Get-Win $B.Id '*is connected') 'OK')
  $pb = Wait-Win $B.Id "People" 10; Start-Sleep 2
  Check (Has-Text $pb 'Test Laptop') 'saved name shown in the device list'
  Check (Has-Text $pb 'Connected') 'connected device shows "Connected"'

  # selecting only selects
  Select-El (Find-Name $pb 'Test Laptop'); Start-Sleep 1
  Check (-not (Has-Text $pb 'still connecting')) 'selecting a connected device does not re-dial'
  Check (Has-Text $pb 'Connected') 'status still Connected after selecting'
  # star
  Invoke-El (Find-Name $pb 'Star'); Start-Sleep 1; Check ((Get-Content "$Scratch\run\B\contacts.json" -Raw) -match '(?i)"(favorite|starred|isfavorite)"\s*:\s*true') 'star saved'
  Shot $pb '07-device-list'
  # search
  Set-Text (Find-Id $pb 'SearchBox') 'zzz'; Start-Sleep 1; Check (Has-Text $pb 'No device matches*') 'search with no match shows an empty message'; Shot $pb '08-search-empty'
  Set-Text (Find-Id $pb 'SearchBox') 'laptop'; Start-Sleep 1; Check (Has-Text $pb 'Test Laptop') 'search by name finds the device'
  Set-Text (Find-Id $pb 'SearchBox') ''; Start-Sleep 1
  # details + history
  Select-El (Find-Name $pb "Test Laptop"); Start-Sleep 1
  Invoke-El (Find-Name $pb 'Details'); $d = Wait-Win $B.Id 'Device details' 6
  Check ([bool]$d) 'Details window opens'; Start-Sleep 1; Shot $d '09-details'
  Invoke-El (Find-Name $d 'Close'); Start-Sleep 1
  Invoke-El (Find-Name $pb 'History'); $h = Wait-Win $B.Id 'History' 6; Check ([bool]$h) 'History window opens'; Shot $h '10-history'; Invoke-El (Find-Name $h 'Close'); Start-Sleep 1

  # Tidy up the small notices on both copies
  function Settle { foreach ($p in @($A, $B)) { foreach ($w in @(Get-Windows $p.Id)) { try { $n = $w.Current.Name } catch { continue }
        if ($n -like '*is connected') { Invoke-El (Find-Name $w 'OK') } elseif ($n -like 'Save a name*') { Invoke-El (Find-Name $w 'Not now') } } } }
  function Row($p, $name) { Select-El (Find-Name (Get-Win $p.Id 'People') $name); Start-Sleep -Milliseconds 700 }

  # Disconnect from the device list. Redials of that device are ignored for one minute (spec), then it asks again.
  Invoke-El (Find-Name $pb 'Disconnect'); Start-Sleep 3; Settle
  $pa = Get-Win $A.Id 'People'; Connect-To $pa 23402; Start-Sleep 3
  Check (-not (Get-Win $B.Id '*wants to connect')) 'right after Disconnect (list), a redial is not let in and shows no question'
  Shot (Get-Win $A.Id 'People') '11-ending-after-disconnect'
  Settle; Write-Host 'waiting 65 s for the redial block to end'; Start-Sleep 65
  Connect-To (Get-Win $A.Id 'People') 23402
  Check (Asked $B '*wants to connect' 10) 'after the block ends, the same device is asked again (question appears)'
  $q = Get-Win $B.Id '*wants to connect'; if ($q) { Shot $q '12-question-known-device'; Press $B '*wants to connect' 'Allow once' }
  Start-Sleep 3; Settle

  # Watch -> HostSessionWindow and RemoteWindow
  Row $A '127.0.0.1:23402'; $pa = Get-Win $A.Id 'People'
  Invoke-El (Find-Name $pa 'Watch'); $wq = Wait-Win $B.Id '*screen*' 10; Check ([bool]$wq) 'watch question appears on the host'
  if ($wq) { Shot $wq '13-question-watch'; Start-Sleep 1; Invoke-El (Find-Name $wq 'Watch only'); Start-Sleep 4 }
  $hs = Wait-Win $B.Id 'Remote access' 8; Check ([bool]$hs) 'HostSessionWindow opens'; if ($hs) { Shot $hs '14-host-session' }
  $rw = Wait-Win $A.Id 'Remote screen' 8; Check ([bool]$rw) 'RemoteWindow opens'
  if ($rw) { Shot $rw '15-remote-window'; Check (Has-Text $rw 'View only') 'RemoteWindow says "View only"' }
  if ($hs) {
    Invoke-El (Find-Name $hs 'Disconnect'); Start-Sleep 4; Settle
    Check (-not (Get-Win $B.Id 'Remote access')) 'HostSessionWindow Disconnect closes the window'
    Connect-To (Get-Win $A.Id 'People') 23402; Start-Sleep 3
    Check (-not (Get-Win $B.Id '*wants to connect')) 'right after Disconnect (host window), a redial is not let in'
    Settle
  }
  foreach ($w in @(Get-Windows $A.Id)) { try { if ($w.Current.Name -like 'Remote screen*') { $w.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() } } catch {} }
  Settle

  # Always allowed (Cancel on the Full control question), then redial with no question
  $pb = Get-Win $B.Id 'People'; Row $B 'Test Laptop'; Invoke-El (Find-Name $pb 'Details'); $d = Wait-Win $B.Id 'Device details' 6
  Select-El (Find-Id $d 'AccessAlways'); Start-Sleep 1
  Select-El (Find-Id $d 'AccessFull'); $full = Wait-Win $B.Id 'Give full*' 5
  Check ([bool]$full) 'Full control asks a second question'
  if ($full) { Shot $full '16-full-control-confirm'; $txt = (Get-Texts $full) -join ' '; Check ($txt -match 'mouse' -and $txt -match 'files' -and $txt -match 'clipboard') 'confirmation names screen, mouse, files and clipboard'; Press $B 'Give full*' 'Cancel' }
  Start-Sleep 1; $d = Get-Win $B.Id 'Device details'; Check ([bool]$d) 'details window still open after Cancel'
  if ($d) { Check ((Find-Id $d 'AccessAlways').Current.IsKeyboardFocusable -ne $null) 'access controls present'; Shot $d '17-details-always' }
  if ($d) { Invoke-El (Find-Name $d 'Close') }; Start-Sleep 1
  $c = Get-Content "$Scratch\run\B\contacts.json" -Raw
  Check ($c -match '(?i)"access"\s*:\s*("always"|1)' ) 'contact is stored as Always allowed (not Full)'
  Write-Host 'waiting 65 s so the earlier Disconnect block has ended'
  Start-Sleep 65
  Connect-To (Get-Win $A.Id 'People') 23402; Start-Sleep 4
  Check (-not (Get-Win $B.Id '*wants to connect')) 'Always allowed: redial gets no question'
  Check ([bool](Wait-Win $B.Id '*is connected' 6)) 'Always allowed: the host only sees the "is connected" notice'
  Settle

  # Block / Unblock / Remove
  Start-Sleep 2; Settle; Start-Sleep 1; $pb = Get-Win $B.Id "People"
  for ($i = 0; $i -lt 3 -and -not $d2; $i++) { Row $B "Test Laptop"; Invoke-El (Find-Name $pb "Details"); $d2 = Wait-Win $B.Id "Device details" 5 }; $d = $d2
  Invoke-El (Find-Name $d 'Block'); Start-Sleep 2; Shot $d '18-details-blocked'
  Check ([bool](Find-Name $d 'Unblock')) 'Block turns into Unblock'
  Start-Sleep 2; Connect-To (Get-Win $A.Id 'People') 23402; Start-Sleep 3
  Check (-not (Get-Win $B.Id '*wants to connect')) 'blocked device gets no question'
  Invoke-El (Find-Name $d 'Unblock'); Start-Sleep 1
  Invoke-El (Find-Name $d 'Remove'); $c = Wait-Win $B.Id 'Remove*' 5; Check ([bool]$c) 'Remove asks once'
  if ($c) { Shot $c '19-remove-confirm'; Invoke-El (Find-Name $c 'Remove'); Start-Sleep 2 }
  $pb = Get-Win $B.Id 'People'; Check (-not (Has-Text $pb 'Test Laptop')) 'removed device is gone from the list'; Shot $pb '20-device-list-after-remove'
} catch { Step "ERROR: $($_.Exception.Message) at $($_.InvocationInfo.PositionMessage) $($_.ScriptStackTrace)"; $script:fail++ } finally {
  $script:log | Set-Content "$Scratch\run\walkthrough-$t.txt"
  Step "failures: $script:fail"
  Stop-Process -Id $A.Id, $B.Id -ErrorAction SilentlyContinue
}
