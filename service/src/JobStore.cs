// Print Monitor - job history. Every job is appended to a monthly tab-separated file
// (<DataDirectory>\jobs\jobs-YYYY-MM.tsv; copy a file before opening it in Excel, which locks it)
// and kept in memory, sorted by time, for fast dashboard queries.
// Load/Append/ApplyRetention/Contains are called from the collector thread only.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace PrintMonitor
{
    internal sealed class JobTimeComparer : IComparer<PrintJob>
    {
        public static readonly JobTimeComparer Instance = new JobTimeComparer();

        public int Compare(PrintJob a, PrintJob b)
        {
            int c = a.TimeUtcTicks.CompareTo(b.TimeUtcTicks);
            return c != 0 ? c : a.RecordId.CompareTo(b.RecordId);
        }
    }

    internal sealed class JobStore
    {
        private const string Header = "#TimeUtc\tRecordId\tJobId\tPrinter\tUser\tComputer\tDocument\tPort\tBytes\tPages\tCopies\tColor";
        private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly List<PrintJob> _jobs = new List<PrintJob>();
        private readonly ReaderWriterLockSlim _lock = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);
        private readonly Dictionary<string, string> _pool = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly string _dir;
        private readonly bool _multiply;
        private volatile bool _loaded;
        private volatile string _loadError;

        public JobStore(string dataDirectory, bool multiplyByCopies)
        {
            _dir = Path.Combine(dataDirectory, "jobs");
            _multiply = multiplyByCopies;
            Directory.CreateDirectory(_dir);
        }

        public bool Loaded { get { return _loaded; } }

        // Set when some stored history could not be read at startup; null when it all loaded.
        public string LoadError { get { return _loadError; } }

        public int Count
        {
            get
            {
                _lock.EnterReadLock();
                try { return _jobs.Count; }
                finally { _lock.ExitReadLock(); }
            }
        }

        // Never throws: a file that cannot be read is skipped and reported (LoadError), so one bad
        // file cannot hide the rest of the history or leave the dashboard waiting for it forever.
        public void Load(int retentionDays)
        {
            long cutoff = DateTime.UtcNow.AddDays(-retentionDays).Ticks;
            List<PrintJob> loaded = new List<PrintJob>();
            string[] files = new string[0];
            int bad = 0, failed = 0;
            try
            {
                files = Directory.GetFiles(_dir, "jobs-*.tsv");
            }
            catch (Exception ex)
            {
                Log.Error("Could not list stored print history in " + _dir, ex, EventIds.HistoryUnreadable);
                _loadError = "Stored print history in " + _dir + " could not be read: " + ex.Message;
            }
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                try
                {
                    using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (StreamReader r = new StreamReader(fs, Encoding.UTF8))
                    {
                        string line;
                        while ((line = r.ReadLine()) != null)
                        {
                            if (line.Length == 0 || line[0] == '#') continue;
                            PrintJob j = ParseLine(line);
                            if (j == null) { bad++; continue; }
                            if (j.TimeUtcTicks < cutoff) continue;
                            loaded.Add(j);
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Error("Could not read " + f + "; its jobs are missing from the dashboard until the service restarts", ex, EventIds.None);
                }
            }
            if (failed > 0)
            {
                _loadError = failed + " stored history file(s) could not be read, so some past jobs are missing. " +
                    "See the service log in " + Path.GetDirectoryName(_dir) + "\\logs.";
                Log.Error("Some stored print history could not be read at startup, so some past jobs are missing " +
                    "from the dashboard. The service log names each file.", null, EventIds.HistoryUnreadable);
            }
            loaded.Sort(JobTimeComparer.Instance);

            // Drop lines written twice (a batch retried after a partial write).
            int kept = 0;
            for (int i = 0; i < loaded.Count; i++)
            {
                if (kept > 0 && loaded[kept - 1].TimeUtcTicks == loaded[i].TimeUtcTicks && loaded[kept - 1].RecordId == loaded[i].RecordId) continue;
                loaded[kept++] = loaded[i];
            }
            if (kept < loaded.Count) loaded.RemoveRange(kept, loaded.Count - kept);

            _lock.EnterWriteLock();
            try
            {
                _jobs.Clear();
                _jobs.AddRange(loaded);
            }
            finally { _lock.ExitWriteLock(); }
            _loaded = true;
            Log.Info("Loaded " + loaded.Count + " stored jobs from " + files.Length + " file(s)" +
                (bad > 0 ? " (" + bad + " unreadable line(s) skipped)" : "") + ".");
        }

        // Writes jobs to disk first, then makes them visible to the dashboard.
        public void Append(IList<PrintJob> jobs)
        {
            if (jobs.Count == 0) return;

            Dictionary<string, StringBuilder> byFile = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
            foreach (PrintJob j in jobs)
            {
                Intern(j);
                j.ComputeTotal(_multiply);
                string file = FileFor(j.TimeUtcTicks);
                StringBuilder sb;
                if (!byFile.TryGetValue(file, out sb))
                {
                    sb = new StringBuilder();
                    byFile[file] = sb;
                }
                sb.Append(FormatLine(j)).Append("\r\n");
            }

            // Open every target file first so a locked file fails the whole batch before anything
            // is written; the batch is then retried on the next poll.
            List<KeyValuePair<FileStream, string>> targets = new List<KeyValuePair<FileStream, string>>();
            try
            {
                foreach (KeyValuePair<string, StringBuilder> kv in byFile)
                {
                    string path = Path.Combine(_dir, kv.Key);
                    FileStream fs;
                    try
                    {
                        fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                    }
                    catch (IOException ex)
                    {
                        throw new IOException("Cannot write " + path + ". If it is open in Excel or another program, close it " +
                            "(use Export CSV in the dashboard, or open a copy). " + ex.Message, ex);
                    }
                    targets.Add(new KeyValuePair<FileStream, string>(fs, kv.Value.ToString()));
                }

                foreach (KeyValuePair<FileStream, string> t in targets)
                {
                    FileStream fs = t.Key;
                    StringBuilder text = new StringBuilder();
                    if (fs.Length == 0)
                    {
                        text.Append(Header).Append("\r\n");
                    }
                    else
                    {
                        // A line cut short by a power loss must not swallow the next job.
                        fs.Seek(-1, SeekOrigin.End);
                        if (fs.ReadByte() != '\n') text.Append("\r\n");
                    }
                    text.Append(t.Value);
                    fs.Seek(0, SeekOrigin.End);
                    byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
            }
            finally
            {
                foreach (KeyValuePair<FileStream, string> t in targets) t.Key.Dispose();
            }

            _lock.EnterWriteLock();
            try
            {
                foreach (PrintJob j in jobs)
                {
                    int n = _jobs.Count;
                    if (n == 0 || JobTimeComparer.Instance.Compare(_jobs[n - 1], j) <= 0)
                    {
                        _jobs.Add(j);
                    }
                    else
                    {
                        int idx = _jobs.BinarySearch(j, JobTimeComparer.Instance);
                        if (idx < 0) idx = ~idx;
                        _jobs.Insert(idx, j);
                    }
                }
            }
            finally { _lock.ExitWriteLock(); }
        }

        public void ApplyRetention(int retentionDays)
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            int removed = 0;
            _lock.EnterWriteLock();
            try
            {
                int idx = LowerBound(_jobs, cutoff.Ticks);
                if (idx > 0)
                {
                    _jobs.RemoveRange(0, idx);
                    removed = idx;
                }
            }
            finally { _lock.ExitWriteLock(); }

            // Delete monthly files that lie entirely before the cutoff month.
            string keepFrom = "jobs-" + cutoff.ToString("yyyy-MM", Inv) + ".tsv";
            bool deleteFailed = false;
            foreach (string f in Directory.GetFiles(_dir, "jobs-*.tsv"))
            {
                string name = Path.GetFileName(f);
                if (string.CompareOrdinal(name.ToLowerInvariant(), keepFrom) < 0)
                {
                    try { File.Delete(f); Log.Info("Retention: deleted " + name); }
                    catch (Exception ex) { Log.Error("Retention: could not delete " + name, ex, EventIds.None); deleteFailed = true; }
                }
            }
            if (deleteFailed)
                Log.Error("Retention could not delete some old history files; it retries every 6 hours. The service log names each file.", null);
            if (removed > 0) Log.Info("Retention: dropped " + removed + " job(s) older than " + retentionDays + " days from memory.");
        }

        // Runs a read-only callback against the time-sorted job list.
        public void Read(Action<List<PrintJob>> reader)
        {
            _lock.EnterReadLock();
            try { reader(_jobs); }
            finally { _lock.ExitReadLock(); }
        }

        // True when a job from this event record is already stored (protects against re-reading
        // events after a crash between writing jobs and saving the collector state).
        public bool Contains(long utcTicks, long recordId)
        {
            _lock.EnterReadLock();
            try
            {
                for (int i = LowerBound(_jobs, utcTicks); i < _jobs.Count && _jobs[i].TimeUtcTicks == utcTicks; i++)
                {
                    if (_jobs[i].RecordId == recordId) return true;
                }
                return false;
            }
            finally { _lock.ExitReadLock(); }
        }

        // First index whose time is >= ticks (list must be time-sorted).
        public static int LowerBound(List<PrintJob> list, long ticks)
        {
            int lo = 0, hi = list.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (list[mid].TimeUtcTicks < ticks) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        private void Intern(PrintJob j)
        {
            j.Printer = Pool(j.Printer);
            j.User = Pool(j.User);
            j.Computer = Pool(j.Computer);
            j.Port = Pool(j.Port);
            // Without the "Allow job name in event logs" policy every document is named
            // "Print Document"; share one string instance instead of one per job.
            if (j.Document == HiddenDocumentName) j.Document = HiddenDocumentName;
        }

        public const string HiddenDocumentName = "Print Document";

        private string Pool(string s)
        {
            if (s == null) return "";
            string existing;
            if (_pool.TryGetValue(s, out existing)) return existing;
            _pool[s] = s;
            return s;
        }

        private static string FileFor(long utcTicks)
        {
            return "jobs-" + new DateTime(utcTicks, DateTimeKind.Utc).ToString("yyyy-MM", Inv) + ".tsv";
        }

        private static string FormatLine(PrintJob j)
        {
            return string.Join("\t", new string[]
            {
                new DateTime(j.TimeUtcTicks, DateTimeKind.Utc).ToString(TimeFormat, Inv),
                j.RecordId.ToString(Inv),
                j.JobId.ToString(Inv),
                Safe(j.Printer),
                Safe(j.User),
                Safe(j.Computer),
                Safe(j.Document),
                Safe(j.Port),
                j.Bytes.ToString(Inv),
                j.Pages.ToString(Inv),
                j.Copies.ToString(Inv),
                j.Color.ToString(Inv)
            });
        }

        private PrintJob ParseLine(string line)
        {
            string[] p = line.Split('\t');
            if (p.Length != 12) return null;
            DateTime t;
            if (!DateTime.TryParseExact(p[0], TimeFormat, Inv,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) return null;

            PrintJob j = new PrintJob();
            j.TimeUtcTicks = t.Ticks;
            long.TryParse(p[1], NumberStyles.Integer, Inv, out j.RecordId);
            int.TryParse(p[2], NumberStyles.Integer, Inv, out j.JobId);
            j.Printer = p[3];
            j.User = p[4];
            j.Computer = p[5];
            j.Document = p[6];
            j.Port = p[7];
            long.TryParse(p[8], NumberStyles.Integer, Inv, out j.Bytes);
            int.TryParse(p[9], NumberStyles.Integer, Inv, out j.Pages);
            if (!int.TryParse(p[10], NumberStyles.Integer, Inv, out j.Copies) || j.Copies < 1) j.Copies = 1;
            if (!int.TryParse(p[11], NumberStyles.Integer, Inv, out j.Color)) j.Color = -1;
            if (j.Printer.Length == 0) return null;
            Intern(j);
            j.ComputeTotal(_multiply);
            return j;
        }

        private static string Safe(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }
    }
}
