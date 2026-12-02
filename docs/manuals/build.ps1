# Builds the PDFs of the Lookit manual and SOPs with Microsoft Edge (headless). Output: docs\manuals\pdf\
$ErrorActionPreference = "Stop"
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
if (-not (Test-Path $edge)) { $edge = "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe" }
if (-not (Test-Path $edge)) { throw "Microsoft Edge not found." }

$out = Join-Path $PSScriptRoot "pdf"
New-Item -ItemType Directory -Force $out | Out-Null
$profile = Join-Path ([IO.Path]::GetTempPath()) "lookit-manual-edge"

Get-ChildItem $PSScriptRoot -Filter *.html | ForEach-Object {
    $pdf = Join-Path $out ($_.BaseName + ".pdf")
    $url = ([Uri]$_.FullName).AbsoluteUri
    Remove-Item $pdf -ErrorAction SilentlyContinue
    # Edge reports progress on stderr, so start it as a process instead of calling it directly.
    Start-Process $edge -Wait -WindowStyle Hidden -ArgumentList @(
        "--headless=new", "--disable-gpu", "--no-pdf-header-footer", "--user-data-dir=`"$profile`"",
        "--print-to-pdf=`"$pdf`"", $url)
    if (-not (Test-Path $pdf)) { throw "No PDF for $($_.Name)" }
    "{0,-34} {1,7:N0} KB" -f ($_.BaseName + ".pdf"), ((Get-Item $pdf).Length / 1KB)
}
