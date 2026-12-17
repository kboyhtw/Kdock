# Test-only helpers: drive Lookit copies through UI Automation (no mouse, no keyboard focus) and save window pictures with PrintWindow.
# Only use with copies started with --data <folder> and --port <port>.
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Pw {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
'@
$script:Root = [Windows.Automation.AutomationElement]::RootElement
function Get-Windows([int]$ProcId) {
  $ok = $false
  $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcId)
  $script:Root.FindAll('Children', $c)
}
function Get-Win([int]$ProcId, [string]$Title) { foreach ($w in Get-Windows $ProcId) { if ($w.Current.Name -like $Title) { return $w } } $null }
function Wait-Win([int]$ProcId, [string]$Title, [int]$Seconds = 10) {
  for ($i = 0; $i -lt $Seconds * 5; $i++) { $w = Get-Win $ProcId $Title; if ($w) { return $w }; Start-Sleep -Milliseconds 200 }
  $null
}
function Find-Id($win, [string]$Id) { $win.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, $Id))) }
function Find-Name($win, [string]$Name) { $win.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $Name))) }
function Invoke-El($el) {
  if (-not $el) { throw 'element not found' }
  $p = $null
  while ($el -and -not $el.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $el = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($el) }
  if (-not $el) { throw 'nothing to invoke' }
  $p.Invoke()
}
function Set-Text($el, [string]$Text) { $el.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Text) }
function Select-El($el) {
  $p = $null
  while ($el -and -not $el.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $el = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($el) }
  if ($p) { $p.Select() }
}
function Get-Texts($win) { foreach ($e in $win.FindAll('Descendants', [Windows.Automation.Condition]::TrueCondition)) { if ($e.Current.ControlType.ProgrammaticName -eq 'ControlType.Text' -and $e.Current.Name) { $e.Current.Name } } }
function Save-Shot($win, [string]$Path) {
  if (-not $win) { Write-Host "NO WINDOW for $Path"; return }
  $h = [IntPtr]$win.Current.NativeWindowHandle
  $r = New-Object Pw+RECT; [Pw]::GetWindowRect($h, [ref]$r) | Out-Null
  $w = $r.R - $r.L; $hgt = $r.B - $r.T
  $bmp = New-Object System.Drawing.Bitmap $w, $hgt
  $g = [System.Drawing.Graphics]::FromImage($bmp); $dc = $g.GetHdc()
  [Pw]::PrintWindow($h, $dc, 2) | Out-Null
  $g.ReleaseHdc($dc); $g.Dispose(); $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
}
# Owned windows (details, questions owned by a window) show up as children of their owner, not of the desktop.
function Get-Windows([int]$ProcId) {
  $ok = $false
  $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcId)
  $win = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Window)
  $top = @(); for ($k = 0; $k -lt 5 -and -not $ok; $k++) { try { $top = @($script:Root.FindAll("Children", $c)); $ok = $true } catch { Start-Sleep -Milliseconds 200 } }
  foreach ($w in $top) {
    $w
    try { foreach ($o in $w.FindAll("Children", $win)) { $o; try { foreach ($o2 in $o.FindAll("Children", $win)) { $o2 } } catch {} } } catch {}
  }
}
