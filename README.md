# Print Monitor (x64 MSI)

A Windows service that records every job printed through a Windows print server and shows it on a web
dashboard. You get pages and jobs per printer, user and computer, trends, busiest hours, printer status,
and a searchable job list with CSV export. It's delivered as a standard **x64 MSI** that you can install
by hand or deploy with GPO, Intune or Configuration Manager.

- **Runs on:** Windows Server 2016 or later (64-bit) with the Print Server role. It uses the
  .NET Framework 4.6.2+ that is built into those versions, so it needs no other prerequisites.
- **Dashboard:** `http://<print-server>:8088/`, or the **Print Monitor Dashboard** shortcut in the Start
  menu on the server. Users sign in with their Windows account, and only `AllowedGroups` can open it.
- **Alerts:** problems are written to the Windows Application log with fixed event IDs, so monitoring
  tools can alert on them (see *Alerts*).

---

## 1. Download

Download the latest `PrintMonitor-<version>-x64.msi` from this repository's **Releases** page, or from the
[`releases` folder](releases/). Its SHA-256 checksum is in the `.sha256` file next to it. The commands
below use `<version>`: put in the version from the file name you downloaded.

The MSI is **not code-signed**, so Windows SmartScreen may warn when you run it by hand. Installing a newer
version upgrades in place and keeps settings and history. Windows Installer refuses to install an older
version over a newer one.

## 2. Install on the print server

Double-click the MSI, or deploy it silently:

```
msiexec /i PrintMonitor-<version>-x64.msi /qn /l*v "%TEMP%\PrintMonitor-install.log"
```

| Property | Default | Meaning |
|---|---|---|
| `ALLOWEDGROUPS` | `BUILTIN\Administrators` | Who may open the dashboard: groups, users or SIDs, comma-separated. `*` = any signed-in domain user. The default is the print server's own Administrators group, which on a domain-joined server includes Domain Admins |
| `PORT` | `8088` | Dashboard port |
| `LOGDOCUMENTNAMES` | *(off)* | `1` turns on the *Allow job name in event logs* policy so document titles are recorded (see Privacy) |
| `EVENTLOGSIZEMB` | `100` | Minimum size of the PrintService Operational event log |

If you leave `PORT` or `ALLOWEDGROUPS` out, the current settings are kept, so upgrades never reset them.

Server admins can open the dashboard without setting anything. To also let in people who aren't admins on
the print server, such as help-desk staff, list their group alongside Administrators:

```
msiexec /i PrintMonitor-<version>-x64.msi /qn ALLOWEDGROUPS="BUILTIN\Administrators,YOURDOMAIN\IT Print Admins" /l*v "%TEMP%\PrintMonitor-install.log"
```

The installer:
- installs to `C:\Program Files\PrintMonitor`;
- creates the **PrintMonitor** service (LocalSystem, automatic delayed start, restarts on failure) and starts it;
- creates `C:\ProgramData\PrintMonitor` for settings, history and logs, limited to SYSTEM and Administrators;
- enables the `Microsoft-Windows-PrintService/Operational` event log, which is **off by default**;
- adds the firewall rule **Print Monitor dashboard** for the port (Domain and Private networks);
- adds a **Print Monitor Dashboard** shortcut (with the Print Monitor icon) to the Start menu for all
  users, which opens the dashboard in the browser (it follows the port in the settings each time setup runs);
- registers the **PrintMonitor** event source, so problems show up in the Windows Application log.

Print Monitor shows its printer icon in the Start menu, in Programs and Features and on `PrintMonitor.exe`.

On first start the service imports whatever print history is still in the event log. From then on it
reads new events every 30 seconds.

**Security check:** if `C:\ProgramData\PrintMonitor` already exists but isn't limited to SYSTEM and
Administrators (or is owned by another account), setup doesn't trust it. It renames the folder to
`PrintMonitor.untrusted-<date>`, starts fresh, and logs this. If the folder was yours, copy what you need back.

**Uninstall:** use Programs and Features, or `msiexec /x PrintMonitor-<version>-x64.msi /qn`. This removes
the service, program files, firewall rule and Start-menu shortcut. Settings and history stay in
`C:\ProgramData\PrintMonitor`; delete that folder if you don't need them.

## 3. Settings: `C:\ProgramData\PrintMonitor\PrintMonitor.ini`

Restart the service after editing (`Restart-Service PrintMonitor`). If you change `Port` or `UseHttps`,
also repair the product (Programs and Features › right-click › Repair) so the firewall rule and the
Start-menu shortcut follow it.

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
- The service holds history in memory: measured at about 110 bytes per job, or about 220 bytes with
  document names recorded. 1,700 jobs/day kept for 2 years is about 130 MB of RAM (265 MB with document
  names) and loads in a few seconds at startup.
- `state-<server>.txt`: the last event-log record read, so nothing is counted twice.
- `logs\printmonitor-YYYYMMDD.log`: service and setup log, kept 14 days.

## Alerts (Windows event log)

Warnings and errors also go to the **Application** log under source **PrintMonitor**, so a monitoring tool
(or Windows event forwarding) can alert on them without anyone opening the dashboard. A problem that keeps
happening is written once an hour, not on every check. Details are always in the service log.

| Event ID | Level | Meaning |
|---|---|---|
| 1001 | Error | Reading print events failed (retried every poll) |
| 1002 | Error | The dashboard couldn't start (port in use, or HTTPS certificate not bound). Print jobs are still recorded |
| 1003 | Error | Some stored history couldn't be read at startup |
| 1004 | Error | The printer list couldn't be read (WMI) |
| 1005 | Error | Some print events couldn't be read and were skipped, so those jobs aren't counted |
| 1000 | Error | Any other error |
| 2001 | Warning | The PrintService Operational log is off, so **nothing is being recorded** |
| 2002 | Warning | Print jobs are missing: the event log overwrote them before they were read |
| 2003 | Warning | Someone not in `AllowedGroups` tried to open the dashboard |
| 2000 | Warning | Any other warning |
| 3001 | Information | Reading print events works again |
| 3002 | Information | The dashboard started after earlier failures |
| 3003 | Information | The PrintService Operational log is on again |

The most useful alerts are **1001**, **2001** and **2002**: each means print jobs aren't being counted.
The service's own start and stop events also appear under the same source.

To look at them: *Event Viewer › Windows Logs › Application › Filter Current Log*, source **PrintMonitor**,
or in PowerShell:

```
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PrintMonitor' } -MaxEvents 50
```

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
| Page won't load anywhere, but the service is running | The dashboard couldn't open its port (in use by another program, or `UseHttps=true` without a bound certificate). Print jobs are still recorded. The service log says why and retries every minute |
| Start-menu shortcut opens the wrong address | It's updated each time setup runs. After changing `Port` or `UseHttps`, repair the product or run `"C:\Program Files\PrintMonitor\PrintMonitor.exe" -setup` elevated |
| No PrintMonitor entries in the Application log | Only problems, recoveries and service start/stop are written, so a healthy service is quiet. If even start/stop is missing, repair the product to register the event source |
| Yellow "Print jobs between ... are missing" warning | The event log filled up and overwrote events before they were read, usually because the service was stopped for a while. Those jobs can't be recovered. If it happens while the service runs, reinstall with a bigger `EVENTLOGSIZEMB` |
| Service won't start | See `C:\ProgramData\PrintMonitor\logs`, or stop the service and run `"C:\Program Files\PrintMonitor\PrintMonitor.exe" -console` elevated to watch it live |

## Project layout

```
service\PrintMonitor.csproj       The service (C#, .NET Framework 4.6.2, x64)
service\src\*.cs                  Collector, storage, reports, web server, setup
service\wwwroot\                  Dashboard (HTML/CSS/JS, no external libraries)
service\PrintMonitor.default.ini  Settings template
tests\                            Automated tests (.NET 8, run by build-linux.sh before every build)
installer\Package.wxs             MSI definition (service, files, setup step)
build-linux.sh                    Runs the tests and builds the MSI (.NET 8 SDK + wixl on Linux)
VERSION                           The version number: change it here, nowhere else
.github\workflows\ci.yml          CI, run by hand (Actions tab): builds on Linux, then on Windows upgrades from the
                                  previous release, checks everything end to end, and uninstalls
.github\workflows\release.yml     Release button (Actions tab): runs CI on the MSI committed in releases\ and,
                                  if it passes, publishes it as a GitHub Release tagged with VERSION
releases\                         Built MSIs
```

`PrintMonitor.exe -setup` re-applies the machine configuration from an elevated prompt.
It accepts `-port`, `-allowedgroups`, `-logdocumentnames 1` and `-eventlogsizemb`.

API endpoints, all GET and all requiring sign-in: `/api/status`, `/api/dashboard`, `/api/jobs`, `/api/export.csv`.
Each takes `from`/`to` (yyyy-MM-dd), plus optional `printer`, `user`, `computer` and `q`.
