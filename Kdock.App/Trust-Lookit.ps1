# Run once as Administrator on each PC that should trust Lookit (this machine and the notebook).
# This does not make public downloads trusted. Microsoft SmartScreen still warns strangers.
param(
    [string] $Certificate = (Join-Path $PSScriptRoot "Lookit.cer")
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path $Certificate)) {
    throw "Certificate not found: $Certificate"
}

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @(
        "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"",
        "-Certificate", "`"$Certificate`""
    )
    exit
}

foreach ($store in @("Cert:\LocalMachine\TrustedPublisher", "Cert:\LocalMachine\Root")) {
    Import-Certificate -FilePath $Certificate -CertStoreLocation $store | Out-Null
}

Write-Host "This PC now trusts Lookit signed by Decimal Tech."
Write-Host "Copy Lookit.cer + Trust-Lookit.ps1 with the exe. Run Trust-Lookit.ps1 once on the other PC."
pause
