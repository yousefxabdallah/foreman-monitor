# Print Monitor (x64 MSI)

A Windows service that records every job printed through a Windows print server and shows it on a web
dashboard. You get pages and jobs per printer, user and computer, trends, busiest hours, printer status,
and a searchable job list with CSV export. It's delivered as a standard **x64 MSI** that you can install
by hand or deploy with GPO, Intune or Configuration Manager.

- **Runs on:** Windows Server 2016 or later (64-bit) with the Print Server role. It uses the
  .NET Framework 4.6.2+ that is built into those versions, so it needs no other prerequisites.
- **Dashboard:** `http://<print-server>:8088/`. Users sign in with their Windows account, and only
  `AllowedGroups` can open it.

---

## 1. Build the MSI (once per release)

On any Windows 10/11 PC or server:

1. Install the **.NET 8 SDK** (or later) from https://dotnet.microsoft.com/download.
   You don't need Visual Studio.
2. Make sure the PC can reach **nuget.org** for the first build. It downloads the WiX toolset and the
   .NET Framework reference assemblies.
3. In PowerShell, in this folder:

   ```powershell
   Set-ExecutionPolicy -Scope Process Bypass
   .\build.ps1 -Version 1.0.1 -CertificateThumbprint <your code-signing certificate thumbprint>
   ```

   The result is `dist\PrintMonitor-1.0.1-x64.msi`.

**Signing.** The script signs `PrintMonitor.exe` first and then the MSI, with SHA-256 and a timestamp. It uses a certificate already installed on the build PC, in `Cert:\CurrentUser\My` or
`Cert:\LocalMachine\My`. A USB token works too if its driver exposes the certificate there. To list
your certificates:

```powershell
Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Format-List Subject, Thumbprint, NotAfter
```

With the Windows SDK installed, the script uses `signtool.exe` with an RFC 3161 timestamp. Otherwise it
uses PowerShell's `Set-AuthenticodeSignature`, which uses the older Authenticode timestamp protocol.
DigiCert's default URL supports both. If your vendor's timestamp server only speaks RFC 3161, install the
Windows SDK (its *Signing Tools* component is enough) and pass `-TimestampUrl`.
Cloud signing services (Azure Trusted Signing, DigiCert KeyLocker, etc.) need their own signtool plug-in.
Replace the `Sign-File` function in `build.ps1` with your vendor's command. Leave out
`-CertificateThumbprint` to build unsigned for testing.

**New releases:** increase `-Version` (1.0.1, 1.1.0, ...). Installing a higher version upgrades in place
and keeps settings and history. Windows Installer refuses to install an older version over a newer one.

**Building on Linux (unsigned):** `./build-linux.sh 1.0.1` builds the same MSI with the .NET 8 SDK and
`wixl` (Ubuntu: `apt-get install dotnet-sdk-8.0 wixl msitools`). WiX 5 is Windows-only, so this uses
`installer/wixl/Package.wxs`, a WiX v3-syntax copy of `installer/Package.wxs`. Change both files together.
It can't code-sign; for a signed release use `build.ps1` on Windows.

## 2. Install on the print server

Double-click the MSI, or deploy it silently:

```
msiexec /i PrintMonitor-1.0.1-x64.msi /qn ALLOWEDGROUPS="BUILTIN\Administrators,GORBEL\IT Print Admins" /l*v "%TEMP%\PrintMonitor-install.log"
```

| Property | Default | Meaning |
|---|---|---|
| `ALLOWEDGROUPS` | `BUILTIN\Administrators` | Who may open the dashboard: groups, users or SIDs, comma-separated. `*` = any signed-in domain user |
| `PORT` | `8088` | Dashboard port |
| `LOGDOCUMENTNAMES` | *(off)* | `1` turns on the *Allow job name in event logs* policy so document titles are recorded (see Privacy) |
| `EVENTLOGSIZEMB` | `100` | Minimum size of the PrintService Operational event log |

If you leave `PORT` or `ALLOWEDGROUPS` out, the current settings are kept, so upgrades never reset them.

The installer:
- installs to `C:\Program Files\PrintMonitor`;
- creates the **PrintMonitor** service (LocalSystem, automatic delayed start, restarts on failure) and starts it;
- creates `C:\ProgramData\PrintMonitor` for settings, history and logs, limited to SYSTEM and Administrators;
- enables the `Microsoft-Windows-PrintService/Operational` event log, which is **off by default**;
- adds the firewall rule **Print Monitor dashboard** for the port (Domain and Private networks).

On first start the service imports whatever print history is still in the event log. From then on it
reads new events every 30 seconds.

**Coming from the earlier script-based version?** Both use the service name `PrintMonitor`.
1. Copy `C:\Program Files\PrintMonitor\PrintMonitor.ini` to `C:\ProgramData\PrintMonitor\` to keep your settings.
2. Run its `uninstall.ps1` (without `-RemoveData`).
3. Install the MSI. Your history in `C:\ProgramData\PrintMonitor` carries over.

**Security check:** if `C:\ProgramData\PrintMonitor` already exists but isn't limited to SYSTEM and
Administrators (or is owned by another account), setup doesn't trust it. It renames the folder to
`PrintMonitor.untrusted-<date>`, starts fresh, and logs this. If the folder was yours, copy what you need back.

**Uninstall:** use Programs and Features, or `msiexec /x PrintMonitor-1.0.1-x64.msi /qn`. This removes
the service, program files and firewall rule. Settings and history stay in `C:\ProgramData\PrintMonitor`;
delete that folder if you don't need them.

## 3. Settings: `C:\ProgramData\PrintMonitor\PrintMonitor.ini`

Restart the service after editing (`Restart-Service PrintMonitor`). If you change `Port`, also repair the
product (Programs and Features › right-click › Repair) so the firewall rule follows it.

| Setting | Default | |
|---|---|---|
| `PrintServer` | *(blank = this machine)* | Server whose log is read. See *Monitoring another server* |
| `Port` | `8088` | Dashboard port |
| `UseHttps` | `false` | Serve over HTTPS (see *HTTPS*) |
| `AllowedGroups` | `BUILTIN\Administrators` | Who may view the dashboard. The default lets in anyone with admin rights on the server, including admins whose browser isn't elevated |
| `Authentication` | `Windows` | `None` turns sign-in off. Testing only |
| `DataDirectory` | `%ProgramData%\PrintMonitor` | History (`jobs\`) and logs (`logs\`) |
| `PollSeconds` | `30` | How often new print events are read |
| `InventoryMinutes` | `5` | How often the printer list and status are refreshed |
| `RetentionDays` | `730` | History older than this is deleted |
| `MultiplyPagesByCopies` | `true` | Count 3 pages × 2 copies as 6 pages |
| `IgnorePrinters` | PDF/XPS/OneNote/Fax | Printers whose jobs are not recorded (`*` and `?` wildcards) |

## What the dashboard shows

| Area | Details |
|---|---|
| Totals | Pages, jobs, active printers, users and computers, pages per job and color share, each compared with the previous period |
| Pages printed | Bars per day (per week or month for long ranges) |
| Busiest hours | Pages by hour of day |
| Printers | Every printer on the server, including ones that printed nothing, with pages, share, jobs, users, color pages, queue, spooler status and last print. Sortable and searchable |
| Top users / Top computers | Ranked by pages |
| Print jobs | Newest first, searchable, with **Export CSV** |

Click a printer, user or computer to filter everything to it. The view is kept in the URL, so you can
bookmark it. The page refreshes every minute.

## How the numbers are counted

- Each printed document creates **event 307** in the PrintService Operational log, with the printer, user,
  client computer, size and page count. Print Monitor stores one row per event.
- **Event 805** carries the copy count and color mode of the same job. When present, pages are multiplied
  by copies and the job is marked Color or Mono. Some drivers, and client-side rendering, don't log it,
  so those jobs count as 1 copy and show color as "—".
- Page counts are what the spooler reports from the driver. Some drivers (label printers, some
  PostScript/PDF drivers) report 0 or 1 page per job; treat those as job counts. For billing-grade page
  counts, use the printers' own meters.
- Only jobs that go **through this print server** are counted. Printing straight to a printer's IP bypasses it.
- Printer **status** comes from the Windows spooler. Many network printers report only Ready or Offline,
  so a jam or low toner may not show here.

## Privacy

Windows records every document as **"Print Document"** unless the policy *Computer Configuration ›
Administrative Templates › Printers › Allow job name in event logs* is enabled. The dashboard shows a
notice when names are hidden. Enable it with `LOGDOCUMENTNAMES=1` or by GPO, but only if your
organisation is comfortable storing document titles, which can reveal sensitive content. A GPO setting
takes precedence over the installer.

Print history (who printed what, where and when) is personal data. Access is limited to `AllowedGroups`,
the data folder is limited to SYSTEM and Administrators, and history is deleted after `RetentionDays`.

## Data

- `jobs\jobs-YYYY-MM.tsv`: one tab-separated file per month (UTC timestamps). To look at one in Excel,
  open a **copy**. Excel locks the file it has open, and the service can't save new jobs until it's
  closed. **Export CSV** in the dashboard is usually easier.
- The service holds history in memory, at about 200 bytes per job. 1,000 jobs/day kept for 2 years is
  about 150 MB of RAM.
- `state-<server>.txt`: the last event-log record read, so nothing is counted twice.
- `logs\printmonitor-YYYYMMDD.log`: service and setup log, kept 14 days.

## Monitoring another server (advanced)

Set `PrintServer=<name>` in the ini file. Enable the Operational log on that server
(`wevtutil sl Microsoft-Windows-PrintService/Operational /e:true /ms:104857600`). Then run the service
as an account (a gMSA is ideal) that is in that server's **Event Log Readers** group and has remote
WMI read access to `root\cimv2`. Allow *Remote Event Log Management* and *WMI* through its firewall.

## HTTPS (optional)

The dashboard uses Windows sign-in, so passwords never cross the network, but page content is plain
HTTP. For HTTPS, set `UseHttps=true` and bind a certificate to the port (elevated):

```
netsh http add sslcert ipport=0.0.0.0:8088 certhash=<THUMBPRINT> appid={6d3f3c1e-7f4b-4c2a-9a59-3b1f0c6e8a11}
```

Then restart the service and browse to `https://<print-server>:8088/`.

## Troubleshooting

| Symptom | Fix |
|---|---|
| Install fails | Read the log from `/l*v` and look for `return value 3`. The setup step logs to `C:\ProgramData\PrintMonitor\logs`, or to `C:\Windows\Temp\PrintMonitor-setup-<id>\` if it failed before that folder was ready |
| Red "Not collecting" badge | The PrintService Operational log is off. Repair the product, or run `wevtutil sl Microsoft-Windows-PrintService/Operational /e:true` |
| Dashboard is empty | Print a test page and wait 30 s. Check *Event Viewer › Applications and Services › Microsoft › Windows › PrintService › Operational* for event 307 |
| "Access denied" page | Your account isn't in `AllowedGroups`. The service log has a line `Dashboard access denied for ...` naming the groups it checked. Group changes need a fresh Windows sign-in |
| Browser keeps asking for a password | Add the server to the *Local intranet* zone, or use its short name |
| Can't reach the page from another PC | Check the firewall rule *Print Monitor dashboard* and that you're on a Domain/Private network |
| Service won't start | See `C:\ProgramData\PrintMonitor\logs`, or stop the service and run `"C:\Program Files\PrintMonitor\PrintMonitor.exe" -console` elevated to watch it live |

## WiX licensing

The MSI is built with the WiX Toolset, pinned in `global.json` to **5.0.2**, the last release before WiX
introduced its Open Source Maintenance Fee (OSMF) in v6. WiX v6 and later require organisations with more
than US$10,000 in annual revenue to sponsor the project. If Gorbel sponsors WiX and you want v7:
set `"WixToolset.Sdk": "7.0.1"` in `global.json` and add `<AcceptEula>wix7</AcceptEula>` to the
`PropertyGroup` in `installer\PrintMonitor.Installer.wixproj`.

WiX is only the build tool. The MSI contains no WiX code.

## Project layout

```
build.ps1                         Builds and signs dist\PrintMonitor-<version>-x64.msi
global.json                       Pins the WiX version
service\PrintMonitor.csproj       The service (C#, .NET Framework 4.6.2, x64)
service\src\*.cs                  Collector, storage, reports, web server, setup
service\wwwroot\                  Dashboard (HTML/CSS/JS, no external libraries)
service\PrintMonitor.default.ini  Settings template
installer\Package.wxs             MSI definition (service, files, setup step)
```

`PrintMonitor.exe -setup` re-applies the machine configuration from an elevated prompt.
It accepts `-port`, `-allowedgroups`, `-logdocumentnames 1` and `-eventlogsizemb`.

API endpoints, all GET and all requiring sign-in: `/api/status`, `/api/dashboard`, `/api/jobs`, `/api/export.csv`.
Each takes `from`/`to` (yyyy-MM-dd), plus optional `printer`, `user`, `computer` and `q`.
