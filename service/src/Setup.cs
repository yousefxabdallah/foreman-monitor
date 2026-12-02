// Print Monitor - machine configuration run by the MSI (as LocalSystem), or by hand from an
// elevated prompt to re-apply settings:
//   PrintMonitor.exe -setup [-port N] [-allowedgroups "A,B"] [-logdocumentnames 1] [-eventlogsizemb N]
//   PrintMonitor.exe -remove
// Empty values keep whatever PrintMonitor.ini already says, so upgrades and repairs never
// overwrite settings an administrator changed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace PrintMonitor
{
    internal static class Setup
    {
        public const string FirewallRuleName = "Print Monitor dashboard";
        public const string ShortcutName = "Print Monitor Dashboard.url";

        // All Users Start menu: C:\ProgramData\Microsoft\Windows\Start Menu\Programs
        private static string ShortcutPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), ShortcutName); }
        }

        public static int Install(Dictionary<string, string> options, string baseDir)
        {
            string configDir = Settings.ConfigDirectory;
            // Until the settings folder is known to be ours, log to a new, unguessably named temp folder.
            Log.Init(TempLogDirectory(), true);
            Log.Info("Setup started (" + string.Join(" ", FormatOptions(options)) + ").");

            // 1. Settings folder, locked to SYSTEM and Administrators (print history is personal data,
            //    and a LocalSystem service reads the settings). A pre-existing folder that is not
            //    already locked down could hold planted files or links, so it is set aside, not reused.
            try
            {
                if (Directory.Exists(configDir) && !IsLockedDown(configDir))
                {
                    string aside = configDir.TrimEnd('\\') + ".untrusted-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                    Directory.Move(configDir, aside);
                    Log.Warn(configDir + " already existed without SYSTEM/Administrators-only permissions. It was renamed to " +
                        aside + " and a new one was created. If you created it yourself, copy PrintMonitor.ini back from there.");
                }
                SecureDirectory(configDir);
            }
            catch (Exception ex)
            {
                Log.Error("Setup could not create or secure " + configDir, ex);
                return 1;
            }
            Log.Init(Path.Combine(configDir, "logs"), true);
            Log.Info("Setup started (" + string.Join(" ", FormatOptions(options)) + ").");

            // 2. PrintMonitor.ini: create it from the default template, then apply the values passed in.
            string ini = Settings.ConfigFile;
            try
            {
                if (!File.Exists(ini))
                {
                    string template = Path.Combine(baseDir, "PrintMonitor.default.ini");
                    if (File.Exists(template)) File.Copy(template, ini);
                    else File.WriteAllText(ini, "Port=8088\r\n", new UTF8Encoding(false));
                    Log.Info("Created " + ini + ".");
                }
                string port = Option(options, "port");
                if (port.Length > 0)
                {
                    int n;
                    if (!int.TryParse(port, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < 1 || n > 65535)
                    {
                        Log.Error("PORT '" + port + "' is not a valid port number (1-65535).", null);
                        return 1;
                    }
                    SetIniValue(ini, "Port", n.ToString(CultureInfo.InvariantCulture));
                }
                string groups = Option(options, "allowedgroups");
                if (groups.Length > 0) SetIniValue(ini, "AllowedGroups", groups);
            }
            catch (Exception ex)
            {
                Log.Error("Setup could not write " + ini, ex);
                return 1;
            }

            Settings settings = Settings.Load(ini, baseDir);
            string dataDir = Path.GetFullPath(settings.DataDirectory);
            if (!string.Equals(dataDir.TrimEnd('\\'), Path.GetFullPath(configDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                // Never rewrite permissions on a drive root or on a folder that already has content
                // (e.g. a mistyped DataDirectory=D:\ must not lock down a whole drive).
                if (string.Equals(Path.GetPathRoot(dataDir), dataDir, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Warn("DataDirectory " + dataDir + " is a drive root; setup left its permissions alone. Use a folder instead.");
                }
                else if (!Directory.Exists(dataDir) || Directory.GetFileSystemEntries(dataDir).Length == 0)
                {
                    try { SecureDirectory(dataDir); }
                    catch (Exception ex) { Log.Error("Setup could not create or secure " + dataDir, ex); return 1; }
                }
                else if (!IsLockedDown(dataDir))
                {
                    Log.Warn("DataDirectory " + dataDir + " already has content and is not limited to SYSTEM and Administrators. " +
                        "Setup left its permissions alone; restrict them yourself (print history is personal data).");
                }
            }

            // 3. Turn on the PrintService Operational log (off by default) and make sure it is big enough.
            if (settings.IsLocalServer)
            {
                int sizeMb = ParseInt(Option(options, "eventlogsizemb"), 100);
                if (sizeMb < 1) sizeMb = 1;
                if (sizeMb > 4096) sizeMb = 4096;
                try
                {
                    using (EventLogConfiguration cfg = new EventLogConfiguration(Collector.LogName))
                    {
                        long wanted = (long)sizeMb * 1024 * 1024;
                        bool changed = false;
                        if (!cfg.IsEnabled) { cfg.IsEnabled = true; changed = true; }
                        if (cfg.MaximumSizeInBytes < wanted) { cfg.MaximumSizeInBytes = wanted; changed = true; }
                        if (changed) cfg.SaveChanges();
                        Log.Info("PrintService Operational log is enabled (max " + (cfg.MaximumSizeInBytes / 1048576) + " MB).");
                    }
                }
                catch (Exception ex)
                {
                    // Not fatal: the dashboard shows "Not collecting" until the log is enabled.
                    Log.Error("Setup could not enable the PrintService Operational log", ex);
                }
            }
            else
            {
                Log.Warn("PrintServer is " + settings.PrintServer + "; enable the PrintService Operational log on that server yourself (see README).");
            }

            // 4. Optional: record document names (policy "Allow job name in event logs").
            if (IsYes(Option(options, "logdocumentnames")))
            {
                try
                {
                    // CreateSubKey opens the key if it exists; it never clears other values.
                    using (RegistryKey key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\Printers"))
                    {
                        key.SetValue("ShowJobTitleInEventLogs", 1, RegistryValueKind.DWord);
                    }
                    Log.Info("Enabled the 'Allow job name in event logs' policy. A domain GPO that sets it will take precedence.");
                }
                catch (Exception ex)
                {
                    Log.Error("Setup could not set the 'Allow job name in event logs' policy", ex);
                }
            }

            // 5. Service: delayed automatic start, restart on failure.
            Run("sc.exe", "config " + Program.ServiceName + " start= delayed-auto");
            Run("sc.exe", "failure " + Program.ServiceName + " reset= 86400 actions= restart/60000/restart/60000/restart/300000");

            // 6. Firewall rule for the dashboard port (Domain and Private networks).
            Run("netsh.exe", "advfirewall firewall delete rule name=\"" + FirewallRuleName + "\"");
            int rc = Run("netsh.exe", "advfirewall firewall add rule name=\"" + FirewallRuleName + "\" dir=in action=allow " +
                "protocol=TCP localport=" + settings.Port.ToString(CultureInfo.InvariantCulture) + " profile=domain,private");
            if (rc == 0) Log.Info("Firewall rule '" + FirewallRuleName + "' allows TCP " + settings.Port + ".");

            // 7. Event source, so the service's warnings and errors appear in the Application log.
            try
            {
                if (!EventLog.SourceExists(Log.EventSource))
                {
                    EventLog.CreateEventSource(Log.EventSource, "Application");
                    Log.Info("Registered event source '" + Log.EventSource + "' in the Application log.");
                }
            }
            catch (Exception ex)
            {
                Log.Error("Setup could not register the '" + Log.EventSource + "' event source; warnings go to the log file only", ex);
            }

            // 8. Start-menu shortcut to the dashboard. A web link written here, not an MSI shortcut, so it
            //    follows the port in PrintMonitor.ini whenever setup runs (install, upgrade, repair, -setup).
            string url = settings.DashboardUrl();
            try
            {
                // Deleted first: Windows keeps an existing file's name, so writing over the old
                // "Print Monitor dashboard.url" would not change its capitalisation.
                if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath);
                File.WriteAllText(ShortcutPath, Settings.DashboardShortcut(url, Path.Combine(baseDir, "PrintMonitor.ico")), new UTF8Encoding(false));
                Log.Info("Start-menu shortcut '" + Path.GetFileNameWithoutExtension(ShortcutName) + "' opens " + url + ".");
            }
            catch (Exception ex)
            {
                Log.Error("Setup could not create the Start-menu shortcut " + ShortcutPath, ex);
            }

            Log.Info("Setup finished. Dashboard: " + url);
            return 0;
        }

        public static int Remove()
        {
            string configDir = Settings.ConfigDirectory;
            Log.Init(Directory.Exists(configDir) && IsLockedDown(configDir) ? Path.Combine(configDir, "logs") : TempLogDirectory(), true);
            Run("netsh.exe", "advfirewall firewall delete rule name=\"" + FirewallRuleName + "\"");
            try { if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath); }
            catch (Exception ex) { Log.Error("Could not remove the Start-menu shortcut " + ShortcutPath, ex); }
            Log.Info("Removed firewall rule '" + FirewallRuleName + "' and the Start-menu shortcut. Settings and print history were kept in " + Settings.ConfigDirectory + ".");
            return 0;
        }

        // Parses "-name value" / "--name value" pairs; a switch with no value gets "1".
        public static Dictionary<string, string> ParseOptions(string[] args)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!IsSwitch(a)) continue;
                string name = a.TrimStart('-');
                string value = "1";
                if (i + 1 < args.Length && !IsSwitch(args[i + 1]))
                {
                    value = args[i + 1];
                    i++;
                }
                result[name] = value;
            }
            return result;
        }

        private static bool IsSwitch(string s)
        {
            if (s == null || s.Length < 2 || s[0] != '-') return false;
            string name = s.TrimStart('-');
            return name.Length > 0 && char.IsLetter(name[0]);
        }

        private static string Option(Dictionary<string, string> options, string name)
        {
            string v;
            return options.TryGetValue(name, out v) && v != null ? v.Trim() : "";
        }

        private static IEnumerable<string> FormatOptions(Dictionary<string, string> options)
        {
            foreach (KeyValuePair<string, string> kv in options) yield return kv.Key + "=" + kv.Value;
        }

        private static bool IsYes(string v)
        {
            v = v.ToLowerInvariant();
            return v == "1" || v == "true" || v == "yes";
        }

        private static int ParseInt(string v, int fallback)
        {
            int n;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) ? n : fallback;
        }

        private static string TempLogDirectory()
        {
            return Path.Combine(Path.GetTempPath(), "PrintMonitor-setup-" + Guid.NewGuid().ToString("N"));
        }

        // True when the folder is a real folder (not a junction or link), its permissions are
        // protected (not inherited), only SYSTEM and Administrators are allowed in, and one of them
        // owns it - as Setup leaves it.
        private static bool IsLockedDown(string dir)
        {
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
                return HasAdminOnlyAcl(dir);
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
        }

        private static bool HasAdminOnlyAcl(string dir)
        {
            DirectorySecurity sec = Directory.GetAccessControl(dir);
            if (!sec.AreAccessRulesProtected) return false;
            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                SecurityIdentifier sid = rule.IdentityReference as SecurityIdentifier;
                if (sid == null) return false;
                if (!sid.IsWellKnown(WellKnownSidType.LocalSystemSid) && !sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)) return false;
            }
            SecurityIdentifier owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner != null && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        }

        private static void SecureDirectory(string dir)
        {
            Directory.CreateDirectory(dir);
            DirectorySecurity ds = new DirectorySecurity();
            ds.SetAccessRuleProtection(true, false);
            InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(dir, ds);
            // Owner = Administrators (LocalSystem may assign it), so no other account keeps owner rights.
            Run("icacls.exe", "\"" + dir + "\" /setowner *S-1-5-32-544 /C /Q");
        }

        // Replaces "Key=..." (outside comments) or appends it, keeping every other line as written.
        private static void SetIniValue(string path, string key, string value)
        {
            List<string> lines = new List<string>(File.ReadAllLines(path));
            bool found = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string t = lines[i].TrimStart();
                int eq = t.IndexOf('=');
                if (t.Length == 0 || t[0] == ';' || t[0] == '#' || eq <= 0) continue;
                if (string.Equals(t.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = key + "=" + value;
                    found = true;
                }
            }
            if (!found) lines.Add(key + "=" + value);
            File.WriteAllText(path, string.Join("\r\n", lines.ToArray()) + "\r\n", new UTF8Encoding(false));
            Log.Info("Set " + key + "=" + value + " in " + path + ".");
        }

        private const int RunTimeoutMs = 120000;

        private static int Run(string exe, string arguments)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), arguments);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    // Read both pipes asynchronously: reading them one after the other can deadlock
                    // when the tool fills the other pipe, and a blocking read would defeat the timeout.
                    StringBuilder text = new StringBuilder();
                    DataReceivedEventHandler collect = delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (text) text.Append(e.Data).Append(' ');
                    };
                    p.OutputDataReceived += collect;
                    p.ErrorDataReceived += collect;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    // This runs inside the MSI; never let a stuck tool hang the install.
                    if (!p.WaitForExit(RunTimeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        Log.Warn(exe + " " + arguments + " did not finish within " + (RunTimeoutMs / 1000) + " s and was stopped.");
                        return -1;
                    }
                    p.WaitForExit(); // waits for the async readers to finish
                    string output;
                    lock (text) output = text.ToString().Trim();
                    if (p.ExitCode != 0)
                        Log.Warn(exe + " " + arguments + " returned " + p.ExitCode + ": " + output);
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Could not run " + exe + " " + arguments, ex);
                return -1;
            }
        }
    }
}
