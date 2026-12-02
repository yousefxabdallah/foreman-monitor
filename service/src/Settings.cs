// Print Monitor - settings loaded from %ProgramData%\PrintMonitor\PrintMonitor.ini (see ConfigFile).
// Written for the C# 5 compiler that ships with .NET Framework 4.x.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace PrintMonitor
{
    internal sealed class Settings
    {
        public string PrintServer = "";
        public int Port = 8088;
        public string[] AllowedGroups = new string[] { @"BUILTIN\Administrators" };
        public bool WindowsAuth = true;
        public bool UseHttps;
        public string DataDirectory = ConfigDirectory;
        public int PollSeconds = 30;
        public int InventoryMinutes = 5;
        public int RetentionDays = 730;
        public bool MultiplyPagesByCopies = true;
        public string WebRoot = "";
        private Regex[] _ignore = new Regex[0];

        // %ProgramData%\PrintMonitor: PrintMonitor.ini, history and logs (kept across upgrades).
        public static string ConfigDirectory
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PrintMonitor"); }
        }

        // %ProgramData%\PrintMonitor\PrintMonitor.ini, created by setup.
        public static string ConfigFile
        {
            get { return Path.Combine(ConfigDirectory, "PrintMonitor.ini"); }
        }

        public bool IsLocalServer
        {
            get
            {
                return string.IsNullOrEmpty(PrintServer)
                    || PrintServer == "."
                    || string.Equals(PrintServer, "localhost", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(PrintServer, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
            }
        }

        public string ServerDisplayName
        {
            get { return IsLocalServer ? Environment.MachineName : PrintServer; }
        }

        // The dashboard's address on this machine, used by the Start-menu shortcut and in log messages.
        // HTTP uses the short computer name, which browsers treat as intranet and sign in to without
        // asking. HTTPS uses the full DNS name, which is what a certificate is normally issued for.
        public string DashboardUrl()
        {
            string host = Environment.MachineName;
            if (UseHttps)
            {
                try
                {
                    string domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
                    if (!string.IsNullOrEmpty(domain)) host += "." + domain;
                }
                catch { }
            }
            return BuildDashboardUrl(UseHttps, host, Port);
        }

        // Contents of the Start-menu shortcut: a web link (.url) with the program's icon.
        internal static string DashboardShortcut(string url, string iconFile)
        {
            return "[InternetShortcut]\r\nURL=" + url + "\r\nIconFile=" + iconFile + "\r\nIconIndex=0\r\n";
        }

        internal static string BuildDashboardUrl(bool https, string host, int port)
        {
            return (https ? "https" : "http") + "://" + host.ToLowerInvariant() + ":" +
                port.ToString(CultureInfo.InvariantCulture) + "/";
        }

        public bool IsIgnored(string printer)
        {
            if (string.IsNullOrEmpty(printer)) return false;
            for (int i = 0; i < _ignore.Length; i++)
            {
                if (_ignore[i].IsMatch(printer)) return true;
            }
            return false;
        }

        public static Settings Load(string iniPath, string baseDir)
        {
            Settings s = new Settings();
            s.WebRoot = Path.Combine(baseDir, "wwwroot");
            s._ignore = BuildIgnore("Microsoft Print to PDF,Microsoft XPS Document Writer,OneNote*,Fax");

            if (!File.Exists(iniPath)) return s;

            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(iniPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }

            string v;
            if (values.TryGetValue("PrintServer", out v)) s.PrintServer = v.TrimStart('\\');
            if (values.TryGetValue("Port", out v)) s.Port = ParseInt(v, s.Port, 1, 65535);
            if (values.TryGetValue("AllowedGroups", out v)) s.AllowedGroups = SplitList(v);
            if (values.TryGetValue("Authentication", out v))
                s.WindowsAuth = !string.Equals(v, "None", StringComparison.OrdinalIgnoreCase);
            if (values.TryGetValue("DataDirectory", out v) && v.Length > 0) s.DataDirectory = Environment.ExpandEnvironmentVariables(v);
            if (values.TryGetValue("UseHttps", out v)) s.UseHttps = ParseBool(v, false);
            if (values.TryGetValue("PollSeconds", out v)) s.PollSeconds = ParseInt(v, s.PollSeconds, 5, 3600);
            if (values.TryGetValue("InventoryMinutes", out v)) s.InventoryMinutes = ParseInt(v, s.InventoryMinutes, 1, 1440);
            if (values.TryGetValue("RetentionDays", out v)) s.RetentionDays = ParseInt(v, s.RetentionDays, 1, 36500);
            if (values.TryGetValue("MultiplyPagesByCopies", out v)) s.MultiplyPagesByCopies = ParseBool(v, s.MultiplyPagesByCopies);
            if (values.TryGetValue("IgnorePrinters", out v)) s._ignore = BuildIgnore(v);
            return s;
        }

        private static Regex[] BuildIgnore(string list)
        {
            List<Regex> result = new List<Regex>();
            foreach (string p in SplitList(list))
            {
                string pattern = "^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
                result.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
            return result.ToArray();
        }

        private static string[] SplitList(string v)
        {
            List<string> items = new List<string>();
            foreach (string part in v.Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = part.Trim();
                if (t.Length > 0) items.Add(t);
            }
            return items.ToArray();
        }

        private static int ParseInt(string v, int fallback, int min, int max)
        {
            int n;
            if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return fallback;
            if (n < min) return min;
            if (n > max) return max;
            return n;
        }

        private static bool ParseBool(string v, bool fallback)
        {
            string t = v.Trim().ToLowerInvariant();
            if (t == "true" || t == "1" || t == "yes") return true;
            if (t == "false" || t == "0" || t == "no") return false;
            return fallback;
        }
    }
}
