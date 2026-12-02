<#
.SYNOPSIS
    Builds dist\PrintMonitor-<Version>-x64.msi, optionally code-signed.

.DESCRIPTION
    Needs: Windows 10/11 or Windows Server, the .NET SDK 8 or later
    (https://dotnet.microsoft.com/download), and access to nuget.org the first time
    (to download the WiX toolset and .NET Framework reference assemblies).
    No administrator rights are needed to build.

    Steps: build PrintMonitor.exe -> sign it -> build the MSI around it -> sign the MSI.

.PARAMETER Version
    Product version, three numbers (e.g. 1.0.0). Increase it for every release you deploy:
    Windows Installer only upgrades over an older version.

.PARAMETER CertificateThumbprint
    Thumbprint of your code-signing certificate in Cert:\CurrentUser\My or Cert:\LocalMachine\My
    (a smart card or token works if its driver exposes the certificate there). Leave out to build unsigned.

.PARAMETER TimestampUrl
    Timestamp server, so signatures stay valid after the certificate expires. signtool (Windows SDK)
    uses RFC 3161; without it, Set-AuthenticodeSignature uses the legacy Authenticode protocol.
    Use the URL your certificate vendor recommends.

.EXAMPLE
    .\build.ps1 -Version 1.0.0

.EXAMPLE
    .\build.ps1 -Version 1.0.0 -CertificateThumbprint 0123456789ABCDEF0123456789ABCDEF01234567
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [string]$CertificateThumbprint,
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$stage = Join-Path $root 'build\stage'
$dist = Join-Path $root 'dist'

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

function Invoke-Native([string]$What, [scriptblock]$Command) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # tools write progress to stderr; judge them by exit code
    & $Command
    $code = $LASTEXITCODE
    $ErrorActionPreference = $previous
    if ($code -ne 0) { throw "$What failed (exit code $code). See the messages above." }
}

# --- Checks ---------------------------------------------------------------------------------
if ($Version -notmatch '^\d{1,3}\.\d{1,3}\.\d{1,5}$') {
    throw 'Version must be three numbers, e.g. 1.0.0 (max 255.255.65535).'
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET SDK was not found. Install the .NET 8 (or later) SDK from https://dotnet.microsoft.com/download and open a new PowerShell window.'
}
$sdks = @(& dotnet --list-sdks)
if ($sdks.Count -eq 0) {
    throw 'dotnet is installed but no SDK is. Install the .NET 8 (or later) SDK, not just the runtime.'
}

$cert = $null
$certInMachineStore = $false
if ($CertificateThumbprint) {
    $thumb = ($CertificateThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Thumbprint -eq $thumb } | Select-Object -First 1
    if (-not $cert) {
        $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq $thumb } | Select-Object -First 1
        $certInMachineStore = [bool]$cert
    }
    if (-not $cert) { throw "No certificate with thumbprint $thumb in Cert:\CurrentUser\My or Cert:\LocalMachine\My." }
    if (-not $cert.HasPrivateKey) { throw "Certificate '$($cert.Subject)' has no private key on this machine." }
    if (@($cert.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq '1.3.6.1.5.5.7.3.3' }).Count -eq 0) {
        throw "Certificate '$($cert.Subject)' is not a code-signing certificate."
    }
    if ($cert.NotAfter -lt (Get-Date)) { throw "Certificate '$($cert.Subject)' expired on $($cert.NotAfter)." }
    Write-Host "Signing with: $($cert.Subject) (expires $($cert.NotAfter.ToString('yyyy-MM-dd')))"
}

function Find-SignTool {
    $onPath = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kits) {
        $found = Get-ChildItem -Path $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.DirectoryName -match '\\x64$' } | Sort-Object FullName | Select-Object -Last 1
        if ($found) { return $found.FullName }
    }
    return $null
}

function Sign-File([string]$Path) {
    if (-not $cert) { return }
    $signtool = Find-SignTool
    if ($signtool) {
        $storeArgs = @()
        if ($certInMachineStore) { $storeArgs = @('/sm') }
        Invoke-Native "Signing $(Split-Path $Path -Leaf)" {
            & $signtool sign /sha1 $cert.Thumbprint @storeArgs /fd SHA256 /tr $TimestampUrl /td SHA256 /d 'Print Monitor' $Path
        }
    } else {
        $result = Set-AuthenticodeSignature -FilePath $Path -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampUrl
        if ($result.Status -ne 'Valid') { throw "Signing $(Split-Path $Path -Leaf) failed: $($result.StatusMessage)" }
    }
    Write-Host "    Signed $(Split-Path $Path -Leaf)"
}

# --- 1. Service ------------------------------------------------------------------------------
Write-Step "Building PrintMonitor.exe $Version"
if (Test-Path $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage, $dist -Force | Out-Null
Invoke-Native 'Building PrintMonitor.exe' {
    & dotnet build (Join-Path $root 'service\PrintMonitor.csproj') -c Release -o $stage "-p:Version=$Version" --nologo
}
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $stage
foreach ($file in @('PrintMonitor.exe', 'PrintMonitor.exe.config', 'PrintMonitor.default.ini', 'README.md',
                    'wwwroot\index.html', 'wwwroot\app.js', 'wwwroot\app.css')) {
    if (-not (Test-Path (Join-Path $stage $file))) { throw "Build output is missing $file." }
}
Sign-File (Join-Path $stage 'PrintMonitor.exe')

# --- 2. MSI ----------------------------------------------------------------------------------
Write-Step 'Building the MSI'
Push-Location $root   # global.json (WiX version pin) is read from here
try {
    Invoke-Native 'Building the MSI' {
        & dotnet build (Join-Path $root 'installer\PrintMonitor.Installer.wixproj') -c Release -p:Platform=x64 `
            "-p:ProductVersion=$Version" "-p:StageDir=$stage" --nologo
    }
} finally {
    Pop-Location
}
$built = Get-ChildItem -Path (Join-Path $root 'installer\bin') -Recurse -Filter 'PrintMonitor.msi' |
    Sort-Object LastWriteTime | Select-Object -Last 1
if (-not $built) { throw 'The MSI build reported success but PrintMonitor.msi was not found under installer\bin.' }

$msi = Join-Path $dist "PrintMonitor-$Version-x64.msi"
Copy-Item -LiteralPath $built.FullName -Destination $msi -Force
Sign-File $msi

# --- Done ------------------------------------------------------------------------------------
$hash = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash
Write-Host ''
Write-Host "Built $msi" -ForegroundColor Green
Write-Host "SHA256 $hash"
if (-not $cert) { Write-Host 'Unsigned build (no -CertificateThumbprint given).' -ForegroundColor Yellow }
Write-Host ''
Write-Host 'Install on the print server (elevated):'
Write-Host "  msiexec /i `"$(Split-Path $msi -Leaf)`" ALLOWEDGROUPS=`"BUILTIN\Administrators,GORBEL\IT Print Admins`" /l*v install.log"
