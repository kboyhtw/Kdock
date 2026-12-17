param(
    [Parameter(Mandatory = $true)]
    [string] $Exe
)

$ErrorActionPreference = "Stop"
try {
    if (-not (Test-Path $Exe)) {
        return
    }

    $subject = "CN=Decimal Tech, O=Decimal Tech"
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -like "*Decimal Tech*" -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
        Select-Object -First 1

    if ($null -eq $cert) {
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $subject `
            -FriendlyName "Decimal Tech Lookit" `
            -KeyExportPolicy Exportable `
            -KeySpec Signature `
            -HashAlgorithm SHA256 `
            -NotAfter (Get-Date).AddYears(10) `
            -CertStoreLocation "Cert:\CurrentUser\My"
    }

    $sign = @{
        FilePath      = $Exe
        Certificate   = $cert
        HashAlgorithm = "SHA256"
    }
    try {
        Set-AuthenticodeSignature @sign -TimestampServer "http://timestamp.digicert.com" | Out-Null
    }
    catch {
        Set-AuthenticodeSignature @sign | Out-Null
    }

    $cer = Join-Path (Split-Path $Exe) "Lookit.cer"
    Export-Certificate -Cert $cert -FilePath $cer | Out-Null

    foreach ($store in @("Cert:\CurrentUser\TrustedPublisher", "Cert:\CurrentUser\Root")) {
        if (-not (Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $cert.Thumbprint })) {
            Import-Certificate -FilePath $cer -CertStoreLocation $store | Out-Null
        }
    }
}
catch {
    Write-Host "Signing skipped: $($_.Exception.Message)"
    exit 0
}
