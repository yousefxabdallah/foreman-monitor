// Print Monitor - simple daily log files in <DataDirectory>\logs (kept 14 days). When enabled, warnings,
// errors and a few recovery notices also go to the Windows Application log (source "PrintMonitor"),
// each kind under its own event ID (EventIds) so monitoring tools can alert on them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace PrintMonitor
{
    // Event IDs in the Application log. Keep them stable: monitoring rules match on them, and the README
    // table lists every one (a test checks it).
    // Rule: text sent to the event log must not contain data that changes each time the same fault repeats
    // (record numbers, file names, counts). The hourly limit works per distinct text, so such text turns a
    // repeating fault into a flood.
    // Put the details in a file-only line (EventIds.None) and send one fixed-text summary.
    internal static class EventIds
    {
        public const int None = 0;                 // log file only
        public const int Error = 1000;             // any other error
        public const int CollectorFailed = 1001;   // reading print events failed
        public const int DashboardFailed = 1002;   // the dashboard could not start (retried every minute)
        public const int HistoryUnreadable = 1003; // stored history could not be read at startup
        public const int InventoryFailed = 1004;   // the printer list (WMI) could not be read
        public const int EventsUnreadable = 1005;  // print events could not be parsed and were skipped
        public const int Warning = 2000;           // any other warning
        public const int LogDisabled = 2001;       // the PrintService Operational log is off: not collecting
        public const int JobsMissing = 2002;       // the event log overwrote events before they were read
        public const int AccessDenied = 2003;      // someone not in AllowedGroups opened the dashboard
        public const int CollectorRecovered = 3001;
        public const int DashboardStarted = 3002;  // started after earlier failures
        public const int LogEnabled = 3003;        // the PrintService Operational log is on again
    }

    internal static class Log
    {
        public const string EventSource = "PrintMonitor";
        private static readonly TimeSpan EventRepeat = TimeSpan.FromHours(1);
        private const int MaxEventText = 30000; // the event log limit is a little under 32K characters

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, DateTime> EventsWritten = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private static string _dir;
        private static bool _console;
        private static bool _eventLog;
        private static DateTime _lastCleanup = DateTime.MinValue;

        // Writes one entry to the Application log. Tests replace it.
        internal static Action<EventLogEntryType, int, string> EventSink = delegate(EventLogEntryType type, int id, string text)
        {
            EventLog.WriteEntry(EventSource, text, type, id);
        };

        public static void Init(string dir, bool toConsole, bool windowsEventLog = false)
        {
            _dir = dir;
            _console = toConsole;
            _eventLog = windowsEventLog;
            try { Directory.CreateDirectory(dir); } catch { }
        }

        // Info goes to the Application log only when given an event ID.
        public static void Info(string message, int eventId = EventIds.None) { Write("INFO ", message, null, eventId); }
        public static void Warn(string message, int eventId = EventIds.Warning) { Write("WARN ", message, null, eventId); }
        public static void Error(string message, Exception ex, int eventId = EventIds.Error) { Write("ERROR", message, ex, eventId); }

        private static void Write(string level, string message, Exception ex, int eventId)
        {
            DateTime now = DateTime.Now;
            StringBuilder sb = new StringBuilder();
            sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.Append(' ').Append(level).Append(' ').Append(message);
            if (ex != null) sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
            string line = sb.ToString();

            lock (Sync)
            {
                if (_console) Console.WriteLine(line);
                if (_eventLog && eventId != EventIds.None) WriteEvent(level, eventId, message, ex, now);
                if (_dir == null) return;
                try
                {
                    string file = Path.Combine(_dir, "printmonitor-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
                    File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
                    if (ex != null && level == "ERROR")
                        File.AppendAllText(file, ex.ToString() + Environment.NewLine, Encoding.UTF8);
                    if ((now - _lastCleanup).TotalHours >= 12) Cleanup(now);
                }
                catch
                {
                    // Logging must never take the service down.
                }
            }
        }

        // The same event (ID and text) is written at most once an hour, so a fault that repeats every
        // poll raises one alert an hour instead of flooding the Application log. Caller holds Sync.
        private static void WriteEvent(string level, int eventId, string message, Exception ex, DateTime now)
        {
            string key = eventId.ToString(CultureInfo.InvariantCulture) + "|" + message + "|" + (ex == null ? "" : ex.Message);
            DateTime last;
            if (EventsWritten.TryGetValue(key, out last) && now - last < EventRepeat) return;
            if (EventsWritten.Count > 500) EventsWritten.Clear();
            EventsWritten[key] = now;

            string text = message;
            if (ex != null) text += "\r\n\r\n" + ex.GetType().Name + ": " + ex.Message;
            text += "\r\n\r\nDetails: " + (_dir ?? "the Print Monitor log folder");
            if (text.Length > MaxEventText) text = text.Substring(0, MaxEventText);
            EventLogEntryType type = level == "ERROR" ? EventLogEntryType.Error
                : (level == "WARN " ? EventLogEntryType.Warning : EventLogEntryType.Information);
            try { EventSink(type, eventId, text); }
            catch { } // the event log being unavailable must not stop the file log
        }

        private static void Cleanup(DateTime now)
        {
            _lastCleanup = now;
            foreach (string f in Directory.GetFiles(_dir, "printmonitor-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(f) < now.AddDays(-14)) File.Delete(f);
                }
                catch { }
            }
        }
    }
}
