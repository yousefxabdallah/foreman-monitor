# Print Monitor - end-to-end check on a real Windows machine (run by CI as an administrator).
# Optionally installs the previous release first and upgrades from it. Then checks the service, setup's
# changes, the dashboard and sign-in, a real test print, the Application-log alerts, and clean uninstall.
# Usage (Windows PowerShell 5.1, elevated):
#   .github\windows-smoke-test.ps1 -Msi <new MSI> [-PreviousMsi <older MSI> -PreviousVersion <x.y.z>]
param(
    [Parameter(Mandatory = $true)][string]$Msi,
    [string]$PreviousMsi = '',
    [string]$PreviousVersion = '',
    [string]$LogDir = (Join-Path $env:RUNNER_TEMP 'printmonitor-logs')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Note for editing: under strict mode, Windows PowerShell 5.1 throws when reading .Count on a function's
# result if it returned nothing or a single item (PowerShell unrolls arrays). Helpers below therefore
# return plain numbers, and lists are always wrapped in @( ).

$version = (Get-Content (Join-Path $PSScriptRoot '..\VERSION') -Raw).Trim()
$url = "http://$($env:COMPUTERNAME.ToLowerInvariant()):8088/"
$printer = 'CI Test Printer'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Print Monitor Dashboard.url'
$ini = Join-Path $env:ProgramData 'PrintMonitor\PrintMonitor.ini'
$today = Get-Date -Format 'yyyy-MM-dd'
$jobsQuery = "from=$today&to=$today&printer=$([uri]::EscapeDataString($printer))"
$failures = New-Object System.Collections.Generic.List[string]
New-Item -ItemType Directory -Force $LogDir | Out-Null

function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host "PASS $what" } else { Write-Host "FAIL $what"; $failures.Add($what) }
}

# True once the condition holds. On timeout, prints the last error the condition threw, so a broken
# check can't pass itself off as "not yet".
function Wait-Until([scriptblock]$condition, [int]$seconds) {
    $end = (Get-Date).AddSeconds($seconds)
    $lastError = $null
    while ((Get-Date) -lt $end) {
        try { if (& $condition) { return $true } } catch { $lastError = $_ }
        Start-Sleep -Seconds 3
    }
    if ($lastError -ne $null) { Write-Host "  (last error while waiting: $($lastError.Exception.GetType().FullName): $($lastError.Exception.Message))" }
    return $false
}

# GET from the dashboard, signed in with this account's Windows credentials or not at all.
function Invoke-Dashboard([string]$path, [bool]$signIn) {
    $req = [System.Net.HttpWebRequest]::Create($url + $path)
    $req.UseDefaultCredentials = $signIn
    $req.Timeout = 30000
    try { $res = $req.GetResponse() }
    catch {
        $e = $_.Exception
        while ($e -ne $null -and -not ($e -is [System.Net.WebException])) { $e = $e.InnerException }
        if ($e -eq $null -or $e.Response -eq $null) { throw }
        $res = $e.Response
    }
    try {
        $reader = New-Object System.IO.StreamReader($res.GetResponseStream())
        return [pscustomobject]@{ Code = [int]$res.StatusCode; Body = $reader.ReadToEnd() }
    }
    finally { $res.Close() }
}

function Get-Status { return (Invoke-Dashboard 'api/status' $true).Body | ConvertFrom-Json }

# Number of today's jobs on the CI printer, as the dashboard reports them.
function Get-JobTotal { return [int](((Invoke-Dashboard "api/jobs?$jobsQuery" $true).Body | ConvertFrom-Json).total) }

# Number of PrintMonitor events with this ID in the Application log.
function Get-AppEventCount([int]$id) {
    return @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintMonitor'; Id = $id } -ErrorAction SilentlyContinue).Count
}

function Get-ArpEntries {
    return , @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'Print Monitor' })
}

function Invoke-Msi([string[]]$arguments, [string]$log) {
    $p = Start-Process msiexec.exe -ArgumentList ($arguments + @('/qn', '/l*v', "`"$log`"")) -Wait -PassThru
    return $p.ExitCode
}

function Install-Msi([string]$path, [string]$label, [string]$log) {
    $code = Invoke-Msi @('/i', "`"$path`"") $log
    Check ($code -eq 0) "$label installs (exit code $code)"
    if ($code -ne 0) { Get-Content $log -Tail 100; exit 1 }
    Check (Wait-Until { (Get-Service PrintMonitor).Status -eq 'Running' } 60) "$label`: service is running"
    Check (Wait-Until { (Invoke-Dashboard 'api/status' $false).Code -eq 401 } 90) "$label`: dashboard asks for Windows sign-in (401 without credentials)"
}

function Send-TestPage([string]$label) {
    "Print Monitor CI test page ($label) $(Get-Date -Format o)" | Out-Printer -Name $printer
}

function Show-PrintEvents {
    Write-Host 'Recent PrintService events:'
    Get-WinEvent -LogName 'Microsoft-Windows-PrintService/Operational' -MaxEvents 20 -ErrorAction SilentlyContinue |
        Format-Table TimeCreated, Id, Message -AutoSize -Wrap | Out-String -Width 200 | Write-Host
}

function Show-ServiceLog {
    Write-Host 'Service log (last 40 lines):'
    Get-ChildItem (Join-Path $env:ProgramData 'PrintMonitor\logs\*.log') -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime | Select-Object -Last 1 | ForEach-Object { Get-Content $_.FullName -Tail 40 } |
        ForEach-Object { Write-Host "  $_" }
}

# ---------- a printer that needs no hardware: a local port that writes to a file ----------
Set-Service Spooler -StartupType Automatic
Start-Service Spooler
$portFile = 'C:\printmonitor-ci\output.prn'
New-Item -ItemType Directory -Force (Split-Path $portFile) | Out-Null
if (-not (Get-PrinterPort -Name $portFile -ErrorAction SilentlyContinue)) { Add-PrinterPort -Name $portFile }
Add-PrinterDriver -Name 'Generic / Text Only'
if (-not (Get-Printer -Name $printer -ErrorAction SilentlyContinue)) {
    Add-Printer -Name $printer -DriverName 'Generic / Text Only' -PortName $portFile
}

# ---------- previous release, with a changed setting and a recorded print job ----------
$jobsBefore = 0
if ($PreviousMsi) {
    Install-Msi $PreviousMsi "previous release $PreviousVersion" (Join-Path $LogDir 'install-previous.log')
    Add-Content -Path $ini -Value "`r`nRetentionDays=731"   # an administrator's change; must survive the upgrade
    Send-TestPage 'before upgrade'
    Check (Wait-Until { (Get-JobTotal) -ge 1 } 180) "previous release $PreviousVersion records a test print"
    $jobsBefore = Get-JobTotal
}

# ---------- install (or upgrade) ----------
$label = if ($PreviousMsi) { "upgrade from $PreviousVersion to $version" } else { "MSI $version" }
Install-Msi $Msi $label (Join-Path $LogDir 'install.log')

Check ((Get-WinEvent -ListLog 'Microsoft-Windows-PrintService/Operational').IsEnabled) 'setup enabled the PrintService Operational log'
Check ([System.Diagnostics.EventLog]::SourceExists('PrintMonitor')) 'setup registered the PrintMonitor event source'
Check ([bool](Get-NetFirewallRule -DisplayName 'Print Monitor dashboard' -ErrorAction SilentlyContinue)) 'setup added the firewall rule'
Check ((Test-Path $shortcut) -and ((Get-Content $shortcut -Raw) -match [regex]::Escape("URL=$url"))) "Start-menu shortcut opens $url"
Check ((Test-Path $shortcut) -and (Get-Item $shortcut).Name -ceq 'Print Monitor Dashboard.url') 'shortcut is named "Print Monitor Dashboard"'
$icon = Join-Path $env:ProgramFiles 'PrintMonitor\PrintMonitor.ico'
Check ((Test-Path $icon) -and (Test-Path $shortcut) -and ((Get-Content $shortcut -Raw) -match [regex]::Escape("IconFile=$icon"))) 'shortcut uses the installed Print Monitor icon'
$arp = Get-ArpEntries
Check ($arp.Count -eq 1) "exactly one Print Monitor entry in Programs and Features (found $($arp.Count))"
if ($arp.Count -eq 1) {
    Check ($arp[0].PSObject.Properties['DisplayVersion'] -and $arp[0].DisplayVersion -eq $version) "Programs and Features shows version $version"
}
# Windows Installer keeps an MSI's Programs and Features icon (ARPPRODUCTICON) in its own product
# registration as ProductIcon, not as DisplayIcon in the Uninstall key.
$product = @(Get-ItemProperty 'HKLM:\SOFTWARE\Classes\Installer\Products\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.PSObject.Properties['ProductName'] -and $_.ProductName -eq 'Print Monitor' })
$productIcon = if ($product.Count -eq 1 -and $product[0].PSObject.Properties['ProductIcon']) { $product[0].ProductIcon } else { '' }
Check ($productIcon -match 'PrintMonitor\.ico$' -and (Test-Path $productIcon)) "Programs and Features shows the Print Monitor icon ($productIcon)"
if (-not ($productIcon -match 'PrintMonitor\.ico$')) {
    Write-Host 'Installer product registration:'; $product | Format-List | Out-String | Write-Host
    Write-Host 'Uninstall entry:'; $arp | Format-List | Out-String | Write-Host
}

# ---------- dashboard and sign-in ----------
$status = Invoke-Dashboard 'api/status' $true
Check ($status.Code -eq 200) "an administrator can open the dashboard (HTTP $($status.Code))"
if ($status.Code -eq 200) {
    $s = $status.Body | ConvertFrom-Json
    Check ($s.version -eq $version) "dashboard reports version $version (got $($s.version))"
    if ($PreviousMsi) { Check ($s.retentionDays -eq 731) "the setting changed before the upgrade was kept (RetentionDays = $($s.retentionDays))" }
}
$page = Invoke-Dashboard '' $true
Check ($page.Code -eq 200 -and $page.Body -match '<script src="app.js"') 'dashboard page is served'
if ($PreviousMsi) {
    Check (Wait-Until { (Get-Status).loaded -and (Get-JobTotal) -ge $jobsBefore } 60) "print history from before the upgrade is kept ($jobsBefore job(s))"
}

# ---------- a test print is recorded ----------
Send-TestPage 'after install'
$seen = Wait-Until { (Get-JobTotal) -ge ($jobsBefore + 1) } 180
Check $seen 'the test print appears in the job list'
if (-not $seen) { Show-PrintEvents }
$csv = Invoke-Dashboard "api/export.csv?$jobsQuery" $true
Check ($csv.Code -eq 200 -and $csv.Body -match [regex]::Escape($printer)) 'CSV export contains the test print'

# ---------- alerts in the Application log ----------
# Turning the PrintService log off must raise event 2001; turning it back on, 3003.
$off = Get-AppEventCount 2001
$on = Get-AppEventCount 3003
wevtutil sl Microsoft-Windows-PrintService/Operational /e:false
Check (Wait-Until { (Get-AppEventCount 2001) -gt $off } 120) 'event 2001 when the PrintService log is turned off'
wevtutil sl Microsoft-Windows-PrintService/Operational /e:true
$alertsOk = Wait-Until { (Get-AppEventCount 3003) -gt $on } 120
Check $alertsOk 'event 3003 when it is turned back on'
if (-not $alertsOk) { Show-ServiceLog }

# ---------- logs ----------
$serviceLogs = Join-Path $env:ProgramData 'PrintMonitor\logs'
Copy-Item (Join-Path $serviceLogs '*.log') $LogDir -ErrorAction SilentlyContinue
$errors = @(Select-String -Path (Join-Path $serviceLogs '*.log') -Pattern ' ERROR ' -ErrorAction SilentlyContinue)
Check ($errors.Count -eq 0) "service log has no errors ($($errors.Count) found)"
$errors | ForEach-Object { Write-Host $_.Line }
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintMonitor' } -ErrorAction SilentlyContinue |
    Format-Table TimeCreated, Id, LevelDisplayName, Message -AutoSize -Wrap | Out-String -Width 200 |
    Set-Content (Join-Path $LogDir 'application-events.txt')

# ---------- uninstall ----------
$code = Invoke-Msi @('/x', "`"$Msi`"") (Join-Path $LogDir 'uninstall.log')
Check ($code -eq 0) "MSI uninstalls (exit code $code)"
Check (-not (Get-Service PrintMonitor -ErrorAction SilentlyContinue)) 'service removed'
Check ((Get-ArpEntries).Count -eq 0) 'Programs and Features entry removed'
Check (-not (Test-Path $shortcut)) 'Start-menu shortcut removed'
Check (-not (Get-NetFirewallRule -DisplayName 'Print Monitor dashboard' -ErrorAction SilentlyContinue)) 'firewall rule removed'
Check (Test-Path $ini) 'settings kept after uninstall'

Write-Host ''
if ($failures.Count -gt 0) {
    Write-Host "$($failures.Count) check(s) failed:"
    $failures | ForEach-Object { Write-Host "  - $_" }
    exit 1
}
Write-Host 'All Windows checks passed.'
