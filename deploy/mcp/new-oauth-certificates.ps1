#Requires -Version 7.5
<#
.SYNOPSIS
    Creates the OAuth signing and encryption certificates and writes them to .env.

.DESCRIPTION
    Outside Development the Dockhand MCP server won't start without two certificates: one signs the tokens Claude and
    ChatGPT get when they connect, the other encrypts them. This script creates both (self-signed,
    RSA 2048, each with a random password) and writes them to .env next to this script.
    Copy the four OAUTH_* lines into the Dockhand stack's environment. See docs/Mcp.md.

    Replacing existing certificates makes everyone who connected an AI app sign in again, so
    the script stops if .env already has them, unless you pass -Force. Other lines in .env are kept.

.PARAMETER Path
    The file to write. Defaults to .env next to this script.

.PARAMETER Years
    How long the certificates are valid. Defaults to 5.

.PARAMETER Force
    Replace certificates that are already in the file. The old file is kept as .env.<timestamp>.bak.

.EXAMPLE
    .\new-oauth-certificates.ps1
#>
[CmdletBinding()]
param(
    [string]$Path = (Join-Path $PSScriptRoot ".env"),
    [ValidateRange(1, 20)]
    [int]$Years = 5,
    [switch]$Force
)

$ErrorActionPreference = "Stop"

$certificates = @(
    @{ Name = "SIGNING"; Usage = [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature }
    @{ Name = "ENCRYPTION"; Usage = [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyEncipherment }
)
$ourLine = '^OAUTH_(SIGNING|ENCRYPTION)_PFX_'

$existing = if (Test-Path $Path) { @(Get-Content $Path) } else { @() }

if ($existing -match $ourLine) {
    if (-not $Force) {
        Write-Host "$Path already has OAuth certificates." -ForegroundColor Yellow
        Write-Host "Replacing them makes everyone who connected an AI app sign in again."
        Write-Host "To replace them anyway, run again with -Force."
        exit 1
    }

    $backup = "$Path.$(Get-Date -Format 'yyyyMMdd-HHmmss').bak"
    Copy-Item $Path $backup
    Write-Host "Kept the old file as $backup" -ForegroundColor DarkGray
}

function New-Pfx([string]$subject, [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]$usage, [string]$password) {
    $rsa = [System.Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
            $subject, $rsa,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
        # The app checks the key usage: signing needs DigitalSignature, encryption KeyEncipherment.
        $request.CertificateExtensions.Add(
            [System.Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new($usage, $true))

        $now = [DateTimeOffset]::UtcNow
        $certificate = $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddYears($Years))
        try {
            return $certificate.ExportPkcs12(
                [System.Security.Cryptography.X509Certificates.Pkcs12ExportPbeParameters]::Pbes2Aes256Sha256, $password)
        }
        finally { $certificate.Dispose() }
    }
    finally { $rsa.Dispose() }
}

$lines = @($existing | Where-Object { $_ -notmatch $ourLine })

foreach ($c in $certificates) {
    # Base64 of random bytes: no characters that need quoting in .env.
    $password = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    $pfx = New-Pfx "CN=Dockhand MCP OAuth $($c.Name)" $c.Usage $password

    $lines += "OAUTH_$($c.Name)_PFX_BASE64=$([Convert]::ToBase64String($pfx))"
    $lines += "OAUTH_$($c.Name)_PFX_PASSWORD=$password"
}

# No BOM: Compose would read it as part of the first variable's name.
Set-Content -Path $Path -Value $lines -Encoding utf8NoBOM

# Read the file back and load each certificate the way the app does, so a bad file fails here
# rather than on the server.
$values = @{}
foreach ($line in Get-Content $Path) {
    $name, $value = $line -split '=', 2
    $values[$name] = $value
}

foreach ($c in $certificates) {
    $certificate = [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12(
        [Convert]::FromBase64String($values["OAUTH_$($c.Name)_PFX_BASE64"]),
        $values["OAUTH_$($c.Name)_PFX_PASSWORD"],
        [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    try {
        $usage = ($certificate.Extensions | Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509KeyUsageExtension] }).KeyUsages
        if (-not $certificate.HasPrivateKey -or -not $usage.HasFlag($c.Usage)) {
            throw "The $($c.Name) certificate in $Path didn't load correctly."
        }
        Write-Host ("{0,-10} {1}, valid until {2:yyyy-MM-dd}" -f $c.Name.ToLower(), $usage, $certificate.NotAfter) -ForegroundColor Green
    }
    finally { $certificate.Dispose() }
}

Write-Host ""
Write-Host "Wrote $Path" -ForegroundColor Green
Write-Host "Keep a copy somewhere safe (a password manager). Deploy with the same file every time."
