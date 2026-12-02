// Print Monitor - simple daily log files in <DataDirectory>\logs (kept 14 days).
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace PrintMonitor
{
    internal static class Log
    {
        private static readonly object Sync = new object();
        private static string _dir;
        private static bool _console;
        private static DateTime _lastCleanup = DateTime.MinValue;

        public static void Init(string dir, bool toConsole)
        {
            _dir = dir;
            _console = toConsole;
            try { Directory.CreateDirectory(dir); } catch { }
        }

        public static void Info(string message) { Write("INFO ", message, null); }
        public static void Warn(string message) { Write("WARN ", message, null); }
        public static void Error(string message, Exception ex) { Write("ERROR", message, ex); }

        private static void Write(string level, string message, Exception ex)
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
