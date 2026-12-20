#Requires -Version 7.5
<#
.SYNOPSIS
    Creates the Dockhand MCP server's OAuth signing and encryption certificates and writes them to .env.

.DESCRIPTION
    Outside Development the MCP server won't start without two certificates: one signs the tokens AI apps get when
    they connect, the other encrypts them. This script creates both (self-signed, RSA 2048, each with a random
    password) and sets the four OAuth__Credentials__* lines in .env next to this script. If .env doesn't exist yet,
    it is created from .env.example first; every other line is kept as it is.

    Replacing existing certificates makes every connected AI app sign in again, so the script stops if .env already
    has real certificates (not the CHANGE_ME placeholders), unless you pass -Force.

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
    @{ Name = "Signing"; Usage = [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature }
    @{ Name = "Encryption"; Usage = [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyEncipherment }
)
$ourKey = '^OAuth__Credentials__(Signing|Encryption)__(Base64|Password)='

if (-not (Test-Path $Path)) {
    $example = Join-Path $PSScriptRoot ".env.example"
    if (-not (Test-Path $example)) { throw "Neither $Path nor $example exists." }
    Copy-Item $example $Path
    Write-Host "Created $Path from .env.example" -ForegroundColor DarkGray
}

$lines = @(Get-Content $Path)

# Real certificates: one of our lines with a value that isn't empty or a CHANGE_ME placeholder.
$hasCertificates = $lines | Where-Object { $_ -match $ourKey -and $_ -notmatch '=(CHANGE_ME.*)?$' }
if ($hasCertificates) {
    if (-not $Force) {
        Write-Host "$Path already has OAuth certificates." -ForegroundColor Yellow
        Write-Host "Replacing them makes every connected AI app sign in again."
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
        # The server checks the key usage: signing needs DigitalSignature, encryption KeyEncipherment.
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

$values = [ordered]@{}
foreach ($c in $certificates) {
    # Base64 of random bytes: no characters that need quoting in .env.
    $password = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    $pfx = New-Pfx "CN=Dockhand MCP OAuth $($c.Name.ToLower())" $c.Usage $password
    $values["OAuth__Credentials__$($c.Name)__Base64"] = [Convert]::ToBase64String($pfx)
    $values["OAuth__Credentials__$($c.Name)__Password"] = $password
}

# Each value replaces its line where it is; a key the file doesn't have yet goes at the end.
$written = @{}
$lines = foreach ($line in $lines) {
    $name = ($line -split '=', 2)[0]
    if ($values.Contains($name)) {
        "$name=$($values[$name])"
        $written[$name] = $true
    }
    else { $line }
}
foreach ($name in $values.Keys) {
    if (-not $written[$name]) { $lines += "$name=$($values[$name])" }
}

if (-not ($lines -match '^OAuth__Credentials__Mode=')) {
    $lines += "OAuth__Credentials__Mode=Certificate"
}

# No BOM: Compose would read it as part of the first variable's name.
Set-Content -Path $Path -Value $lines -Encoding utf8NoBOM

# Read the file back and load each certificate the way the server does, so a bad file fails here rather than on the
# server.
$read = @{}
foreach ($line in Get-Content $Path) {
    $name, $value = $line -split '=', 2
    $read[$name] = $value
}

foreach ($c in $certificates) {
    $certificate = [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12(
        [Convert]::FromBase64String($read["OAuth__Credentials__$($c.Name)__Base64"]),
        $read["OAuth__Credentials__$($c.Name)__Password"],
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
Write-Host "Keep a copy somewhere safe (a password manager). Deploy with the same certificates every time."
