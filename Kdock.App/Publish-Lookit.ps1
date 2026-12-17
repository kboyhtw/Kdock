$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$proj = Join-Path $PSScriptRoot "Kdock.App.csproj"

dotnet publish $proj -c Release -o (Join-Path $root "publish\portable")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet publish $proj -c Release -o (Join-Path $root "publish\small") -p:LookitKind=framework
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Get-ChildItem (Join-Path $root "publish\small"), (Join-Path $root "publish\portable") -Filter *.pdb -ErrorAction SilentlyContinue |
    Remove-Item -Force
foreach ($dir in @((Join-Path $root "publish\small"), (Join-Path $root "publish\portable"))) {
    Copy-Item (Join-Path $PSScriptRoot "Trust-Lookit.ps1") $dir -Force
}

Get-ChildItem (Join-Path $root "publish\portable\Kdock.App.exe"), (Join-Path $root "publish\small\Kdock.App.exe") |
    ForEach-Object { "{0:N1} MB  {1}" -f ($_.Length / 1MB), $_.FullName }
