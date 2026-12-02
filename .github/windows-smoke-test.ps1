# Print Monitor - end-to-end check on a real Windows machine (run by CI as an administrator).
# Installs the MSI, checks the service, setup's changes, the dashboard and sign-in, prints a test page
# and waits for it to appear, checks the Application-log alerts, then uninstalls and checks cleanup.
# Usage (Windows PowerShell 5.1, elevated):  .github\windows-smoke-test.ps1 -Msi <path to MSI>
param(
    [Parameter(Mandatory = $true)][string]$Msi,
    [string]$LogDir = (Join-Path $env:RUNNER_TEMP 'printmonitor-logs')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$version = (Get-Content (Join-Path $PSScriptRoot '..\VERSION') -Raw).Trim()
$url = "http://$($env:COMPUTERNAME.ToLowerInvariant()):8088/"
$printer = 'CI Test Printer'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Print Monitor Dashboard.url'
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

# Filtered by ID after fetching: in the first CI runs, adding Id to the FilterHashtable never matched
# these events even though they were there (see Show-AlertDiagnostics for the exact error).
function Get-AppEvents([int]$id) {
    @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintMonitor' } -ErrorAction SilentlyContinue |
        Where-Object { $_.Id -eq $id })
}

function Invoke-Msi([string[]]$arguments, [string]$log) {
    $p = Start-Process msiexec.exe -ArgumentList ($arguments + @('/qn', '/l*v', "`"$log`"")) -Wait -PassThru
    return $p.ExitCode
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

# ---------- install ----------
$installLog = Join-Path $LogDir 'install.log'
$code = Invoke-Msi @('/i', "`"$Msi`"") $installLog
Check ($code -eq 0) "MSI installs (exit code $code)"
if ($code -ne 0) { Get-Content $installLog -Tail 100; exit 1 }

Check (Wait-Until { (Get-Service PrintMonitor).Status -eq 'Running' } 60) 'PrintMonitor service is running'
Check ((Get-WinEvent -ListLog 'Microsoft-Windows-PrintService/Operational').IsEnabled) 'setup enabled the PrintService Operational log'
Check ([System.Diagnostics.EventLog]::SourceExists('PrintMonitor')) 'setup registered the PrintMonitor event source'
Check ([bool](Get-NetFirewallRule -DisplayName 'Print Monitor dashboard' -ErrorAction SilentlyContinue)) 'setup added the firewall rule'
Check ((Test-Path $shortcut) -and ((Get-Content $shortcut -Raw) -match [regex]::Escape("URL=$url"))) "Start-menu shortcut opens $url"
Check ((Get-Item $shortcut).Name -ceq 'Print Monitor Dashboard.url') 'shortcut is named "Print Monitor Dashboard"'
$icon = Join-Path $env:ProgramFiles 'PrintMonitor\PrintMonitor.ico'
Check ((Test-Path $icon) -and ((Get-Content $shortcut -Raw) -match [regex]::Escape("IconFile=$icon"))) 'shortcut uses the installed Print Monitor icon'
$arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'Print Monitor' })
Check ($arp.Count -eq 1) "exactly one Print Monitor entry in Programs and Features (found $($arp.Count))"
Check ($arp.Count -eq 1 -and $arp[0].PSObject.Properties['DisplayIcon'] -and $arp[0].DisplayIcon -match 'PrintMonitor\.ico') 'Programs and Features shows the Print Monitor icon'

# ---------- dashboard and sign-in ----------
Check (Wait-Until { (Invoke-Dashboard 'api/status' $false).Code -eq 401 } 90) 'dashboard asks for Windows sign-in (401 without credentials)'
$status = Invoke-Dashboard 'api/status' $true
Check ($status.Code -eq 200) "an administrator can open the dashboard (HTTP $($status.Code))"
if ($status.Code -eq 200) {
    $s = $status.Body | ConvertFrom-Json
    Check ($s.version -eq $version) "dashboard reports version $version (got $($s.version))"
}
$page = Invoke-Dashboard '' $true
Check ($page.Code -eq 200 -and $page.Body -match '<script src="app.js"') 'dashboard page is served'

# ---------- a test print is recorded ----------
"Print Monitor CI test page $(Get-Date -Format o)" | Out-Printer -Name $printer
$today = Get-Date -Format 'yyyy-MM-dd'
$query = "from=$today&to=$today&printer=$([uri]::EscapeDataString($printer))"
$seen = Wait-Until { ((Invoke-Dashboard "api/jobs?$query" $true).Body | ConvertFrom-Json).total -ge 1 } 180
Check $seen 'the test print appears in the job list'
if (-not $seen) {
    Write-Host 'Recent PrintService events:'
    Get-WinEvent -LogName 'Microsoft-Windows-PrintService/Operational' -MaxEvents 20 -ErrorAction SilentlyContinue |
        Format-Table TimeCreated, Id, Message -AutoSize -Wrap | Out-String -Width 200 | Write-Host
}
$csv = Invoke-Dashboard "api/export.csv?$query" $true
Check ($csv.Code -eq 200 -and $csv.Body -match [regex]::Escape($printer)) 'CSV export contains the test print'

# ---------- alerts in the Application log ----------
# Turning the PrintService log off must raise event 2001; turning it back on, 3003.
function Show-AlertDiagnostics {
    Write-Host "PrintService Operational log enabled: $((Get-WinEvent -ListLog 'Microsoft-Windows-PrintService/Operational').IsEnabled)"
    Write-Host 'PrintMonitor events in the Application log:'
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintMonitor' } -ErrorAction SilentlyContinue |
        ForEach-Object { Write-Host ("  {0:HH:mm:ss} {1} {2}: {3}" -f $_.TimeCreated, $_.Id, $_.LevelDisplayName, (($_.Message -split "`n")[0])) }
    try {
        $n = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintMonitor'; Id = 2001 } -ErrorAction Stop).Count
        Write-Host "FilterHashtable with Id = 2001 found $n event(s)"
    }
    catch { Write-Host "FilterHashtable with Id = 2001 failed: $($_.Exception.GetType().FullName): $($_.Exception.Message)" }
    try { Write-Host "Get-AppEvents 2001 outside the wait loop: $((Get-AppEvents 2001).Count) event(s)" }
    catch { Write-Host "Get-AppEvents 2001 outside the wait loop failed: $($_.Exception.GetType().FullName): $($_.Exception.Message)" }
    Write-Host 'Service log (last 40 lines):'
    Get-ChildItem (Join-Path $env:ProgramData 'PrintMonitor\logs\*.log') -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime | Select-Object -Last 1 | ForEach-Object { Get-Content $_.FullName -Tail 40 } |
        ForEach-Object { Write-Host "  $_" }
}

$before = $failures.Count
wevtutil sl Microsoft-Windows-PrintService/Operational /e:false
Write-Host "wevtutil disable exit code: $LASTEXITCODE"
Check (Wait-Until { (Get-AppEvents 2001).Count -ge 1 } 120) 'event 2001 when the PrintService log is turned off'
wevtutil sl Microsoft-Windows-PrintService/Operational /e:true
Write-Host "wevtutil enable exit code: $LASTEXITCODE"
Check (Wait-Until { (Get-AppEvents 3003).Count -ge 1 } 120) 'event 3003 when it is turned back on'
if ($failures.Count -gt $before -or $env:PRINTMONITOR_CI_DIAGNOSTICS) { Show-AlertDiagnostics }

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
Check (-not (Test-Path $shortcut)) 'Start-menu shortcut removed'
Check (-not (Get-NetFirewallRule -DisplayName 'Print Monitor dashboard' -ErrorAction SilentlyContinue)) 'firewall rule removed'
Check (Test-Path (Join-Path $env:ProgramData 'PrintMonitor\PrintMonitor.ini')) 'settings kept after uninstall'

Write-Host ''
if ($failures.Count -gt 0) {
    Write-Host "$($failures.Count) check(s) failed:"
    $failures | ForEach-Object { Write-Host "  - $_" }
    exit 1
}
Write-Host 'All Windows checks passed.'
