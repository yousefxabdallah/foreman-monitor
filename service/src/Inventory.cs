// Print Monitor - printer list and queue state from WMI (Win32_Printer / Win32_PrintJob).
using System;
using System.Collections.Generic;
using System.Management;

namespace PrintMonitor
{
    internal sealed class PrinterInfo
    {
        public string Name = "";
        public string ShareName = "";
        public string Location = "";
        public string Comment = "";
        public string Driver = "";
        public string Port = "";
        public string Status = "Unknown";
        public bool Shared;
        public bool Problem;
        public int QueuedJobs;
    }

    internal sealed class Inventory
    {
        private readonly Settings _settings;
        private readonly object _sync = new object();
        private Dictionary<string, PrinterInfo> _printers = new Dictionary<string, PrinterInfo>(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastRefreshUtc = DateTime.MinValue;
        private string _lastError;

        public Inventory(Settings settings)
        {
            _settings = settings;
        }

        public DateTime LastRefreshUtc { get { lock (_sync) { return _lastRefreshUtc; } } }
        public string LastError { get { lock (_sync) { return _lastError; } } }

        public Dictionary<string, PrinterInfo> Snapshot()
        {
            lock (_sync) { return _printers; }
        }

        public void Refresh()
        {
            try
            {
                string path = _settings.IsLocalServer ? @"\\.\root\cimv2" : @"\\" + _settings.PrintServer + @"\root\cimv2";
                ManagementScope scope = new ManagementScope(path);
                scope.Connect();
                EnumerationOptions options = new EnumerationOptions();
                options.Timeout = TimeSpan.FromSeconds(60);
                options.Rewindable = false;
                options.ReturnImmediately = true;

                Dictionary<string, PrinterInfo> result = new Dictionary<string, PrinterInfo>(StringComparer.OrdinalIgnoreCase);
                ObjectQuery printerQuery = new ObjectQuery(
                    "SELECT Name, ShareName, Location, Comment, DriverName, PortName, PrinterStatus, " +
                    "WorkOffline, Shared, DetectedErrorState FROM Win32_Printer");
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, printerQuery, options))
                using (ManagementObjectCollection items = searcher.Get())
                {
                    foreach (ManagementBaseObject mo in items)
                    {
                        using (mo)
                        {
                            PrinterInfo p = new PrinterInfo();
                            p.Name = Str(mo["Name"]);
                            if (p.Name.Length == 0 || _settings.IsIgnored(p.Name)) continue;
                            p.ShareName = Str(mo["ShareName"]);
                            p.Location = Str(mo["Location"]);
                            p.Comment = Str(mo["Comment"]);
                            p.Driver = Str(mo["DriverName"]);
                            p.Port = Str(mo["PortName"]);
                            p.Shared = Bool(mo["Shared"]);
                            bool offline = Bool(mo["WorkOffline"]);
                            p.Status = DescribeStatus(Num(mo["PrinterStatus"]), Num(mo["DetectedErrorState"]), offline, out p.Problem);
                            result[p.Name] = p;
                        }
                    }
                }

                // Win32_PrintJob.Name is "<printer name>, <job id>".
                ObjectQuery jobQuery = new ObjectQuery("SELECT Name FROM Win32_PrintJob");
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, jobQuery, options))
                using (ManagementObjectCollection items = searcher.Get())
                {
                    foreach (ManagementBaseObject mo in items)
                    {
                        using (mo)
                        {
                            string name = Str(mo["Name"]);
                            int comma = name.LastIndexOf(',');
                            if (comma <= 0) continue;
                            PrinterInfo p;
                            if (result.TryGetValue(name.Substring(0, comma).Trim(), out p)) p.QueuedJobs++;
                        }
                    }
                }

                lock (_sync)
                {
                    _printers = result;
                    _lastRefreshUtc = DateTime.UtcNow;
                    _lastError = null;
                }
            }
            catch (Exception ex)
            {
                lock (_sync) { _lastError = "Printer list (WMI): " + ex.Message; }
                Log.Error("Could not read the printer list from " + _settings.ServerDisplayName + " via WMI", ex, EventIds.InventoryFailed);
            }
        }

        private static string DescribeStatus(int printerStatus, int errorState, bool offline, out bool problem)
        {
            problem = false;
            string error = null;
            switch (errorState)
            {
                case 3: error = "Low paper"; break;
                case 4: error = "Out of paper"; break;
                case 5: error = "Low toner"; break;
                case 6: error = "Out of toner"; break;
                case 7: error = "Door open"; break;
                case 8: error = "Paper jam"; break;
                case 9: error = "Offline"; break;
                case 10: error = "Service requested"; break;
                case 11: error = "Output bin full"; break;
            }
            if (offline) { problem = true; return "Offline"; }
            if (error != null) { problem = true; return error; }
            switch (printerStatus)
            {
                case 3: return "Ready";
                case 4: return "Printing";
                case 5: return "Warming up";
                case 6: problem = true; return "Stopped";
                case 7: problem = true; return "Offline";
                default: return "Unknown";
            }
        }

        private static string Str(object o)
        {
            return o == null ? "" : Convert.ToString(o).Trim();
        }

        private static bool Bool(object o)
        {
            return o != null && Convert.ToBoolean(o);
        }

        private static int Num(object o)
        {
            if (o == null) return 0;
            try { return Convert.ToInt32(o); }
            catch { return 0; }
        }
    }
}
