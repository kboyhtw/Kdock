# Walk-through of the internet path with a LOCAL server only: Kdock.Server on a free localhost port, two copies signed in to it,
# a call by ID, and the "same ID, different key" case from a third copy. Never contacts any hosted server.
# Usage: powershell -File Run-Internet.ps1 -Scratch <scratchpad> [-Theme Dark|Light]
param([Parameter(Mandatory)][string]$Scratch, [ValidateSet('Dark', 'Light')][string]$Theme = 'Dark')
. "$PSScriptRoot\UiTools.ps1"
$ErrorActionPreference = 'Stop'
$exe = "$Scratch\art-ui\bin\Kdock.App\debug\Kdock.App.exe"
$srvExe = "$Scratch\art-ui\bin\Kdock.Server\debug\Kdock.Server.exe"
$srvPort = 23490
$script:fail = 0; $log = @()
function Check($ok, $what) { if ($ok) { $s = "PASS  $what" } else { $script:fail++; $s = "FAIL  $what" }; $script:log += $s; Write-Host $s }
function Has-Text($w, $text) { if (-not $w) { return $false }; [bool](Get-Texts $w | Where-Object { $_ -like "*$text*" }) }
function Start-Copy($n, $port, [switch]$NoServer) {
  $d = "$Scratch\run\$n"; New-Item -ItemType Directory -Force $d | Out-Null
  '{"theme":"' + $Theme + '"}' | Set-Content "$d\settings.json"
  if (-not $NoServer) { "127.0.0.1:$srvPort" | Set-Content "$d\server.txt" }
  Start-Process $exe -ArgumentList '--data', $d, '--port', $port -PassThru
}
function Open-People($p) { $null = Wait-Win $p.Id 'Lookit' 15; Start-Sleep 2; Invoke-El (Find-Id (Get-Win $p.Id 'Lookit') 'PeopleButton'); Wait-Win $p.Id 'People' }
function My-Id($w) { (Get-Texts $w | Where-Object { $_ -match '^\d{3} \d{3} \d{4}$' } | Select-Object -First 1) }

Remove-Item -Recurse -Force "$Scratch\run\srv", "$Scratch\run\IA", "$Scratch\run\IB", "$Scratch\run\IC" -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force "$Scratch\run\srv" | Out-Null
$env:LOOKIT_DATA = "$Scratch\run\srv"
$srv = Start-Process $srvExe -ArgumentList $srvPort -PassThru -WindowStyle Hidden
$procs = @($srv)
try {
  $up = $false
  for ($i = 0; $i -lt 20 -and -not $up; $i++) { Start-Sleep 1; try { $up = (Invoke-WebRequest "http://127.0.0.1:$srvPort/api/health" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200 } catch { } }
  Check $up 'local server answers /api/health on a free localhost port'
  $A = Start-Copy 'IA' 23411; $B = Start-Copy 'IB' 23412; $procs += $A, $B
  $pa = Open-People $A; $pb = Open-People $B
  Start-Sleep 6
  $idA = My-Id $pa; $idB = My-Id $pb
  Check ($idA -and $idB -and $idA -ne $idB) 'both copies show their own ID'
  $digitsB = ($idB -replace ' ', '')
  # A calls B by its 10-digit ID; the route is the local server
  Set-Text (Find-Id $pa 'NewChatBox') $digitsB; Invoke-El (Find-Name $pa 'Connect')
  $q = Wait-Win $B.Id 'New device*' 20
  Check ([bool]$q) 'the call arrives through the server and B is asked first'
  if ($q) { Start-Sleep -Milliseconds 800; Invoke-El (Find-Name $q 'Allow once') }
  Start-Sleep 4
  $pa = Get-Win $A.Id 'People'
  Check (Has-Text $pa 'Connected') 'A shows Connected after B allowed'
  $reqs = (Invoke-WebRequest "http://127.0.0.1:$srvPort/api/health" -UseBasicParsing).Content
  Check ($reqs.Length -gt 0) 'server still healthy during the call'

  # same ID, different key: a third copy starts with B's ID file but its own new key
  New-Item -ItemType Directory -Force "$Scratch\run\IC" | Out-Null
  Copy-Item "$Scratch\run\IB\desk.id" "$Scratch\run\IC\desk.id"
  $C = Start-Copy 'IC' 23413; $procs += $C
  Start-Sleep 15
  Write-Host ("C windows: " + ((Get-Windows $C.Id | % { $_.Current.Name }) -join " | "))
  $wc = Get-Win $C.Id 'People'
  if (-not $wc) { $main = Get-Windows $C.Id | ? { Find-Id $_ 'PeopleButton' } | Select-Object -First 1; $notice = Get-Windows $C.Id | ? { Has-Text $_ 'ID changed' } | Select-Object -First 1; Check ([bool]$notice) 'copy C is told its ID changed'; Invoke-El (Find-Id $main 'PeopleButton'); $wc = Wait-Win $C.Id 'People' }
  $idC = My-Id $wc
  Check ($idC -and $idC -ne $idB) 'a different key cannot take over B''s ID: copy C ends with a new ID'
  # B is still signed in under its own ID and A can still see it
  Check ((My-Id (Get-Win $B.Id 'People')) -eq $idB) 'B keeps its ID'
} catch {
  $script:fail++; $log += "ERROR $($_.Exception.Message) at line $($_.InvocationInfo.ScriptLineNumber)"; Write-Host $log[-1]
} finally {
  foreach ($p in $procs) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { } }
}
$log | Set-Content "$Scratch\run\internet-$($Theme.ToLower()).txt"
Write-Host "failures: $script:fail"
