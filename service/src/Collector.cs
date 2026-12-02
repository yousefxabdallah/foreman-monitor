// Print Monitor - reads new print events from Microsoft-Windows-PrintService/Operational.
//   Event 307 = a document was printed (printer, user, computer, pages, bytes).
//   Event 805 = rendering details for the same job (copies, color); used to enrich 307.
// The last event record read is kept in <DataDirectory>\state-<server>.txt so nothing is read twice.
using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Text;

namespace PrintMonitor
{
    internal sealed class Collector
    {
        public const string LogName = "Microsoft-Windows-PrintService/Operational";
        private const int BatchSize = 500;
        private static readonly long RenderWindowTicks = TimeSpan.FromHours(2).Ticks;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly Settings _settings;
        private readonly JobStore _store;
        private readonly string _statePath;
        private readonly Dictionary<int, RenderInfo> _render = new Dictionary<int, RenderInfo>();
        private readonly object _sync = new object();

        private long _lastRecordId;
        private long _lastEventTicks;
        private DateTime _lastPollUtc = DateTime.MinValue;
        private DateTime _lastSuccessUtc = DateTime.MinValue;
        private string _lastError;
        private string _lastWarning;
        private int _logEnabled = -1; // -1 unknown, 0 disabled, 1 enabled
        private long _jobsCollected;
        private bool _busy;
        private volatile bool _stopRequested;
        private bool _failing; // collector thread only: the last poll threw

        public Collector(Settings settings, JobStore store)
        {
            _settings = settings;
            _store = store;
            string safeName = settings.ServerDisplayName;
            foreach (char c in Path.GetInvalidFileNameChars()) safeName = safeName.Replace(c, '_');
            _statePath = Path.Combine(settings.DataDirectory, "state-" + safeName.ToLowerInvariant() + ".txt");
        }

        public DateTime LastPollUtc { get { lock (_sync) { return _lastPollUtc; } } }
        public DateTime LastSuccessUtc { get { lock (_sync) { return _lastSuccessUtc; } } }
        public string LastError { get { lock (_sync) { return _lastError; } } }
        // Kept until the service restarts: print jobs were lost because the log overwrote them first.
        public string LastWarning { get { lock (_sync) { return _lastWarning; } } }
        public int LogEnabled { get { lock (_sync) { return _logEnabled; } } }
        public long JobsCollected { get { lock (_sync) { return _jobsCollected; } } }
        public bool Busy { get { lock (_sync) { return _busy; } } }

        public void RequestStop()
        {
            _stopRequested = true;
        }

        public void Initialize()
        {
            LoadState();
            Log.Info("Monitoring " + LogName + " on " + _settings.ServerDisplayName + ", starting after event record " + _lastRecordId + ".");
        }

        public void Poll()
        {
            EventLogSession session = null;
            lock (_sync) { _busy = true; }
            try
            {
                if (!_settings.IsLocalServer) session = new EventLogSession(_settings.PrintServer);

                int enabledState = -1;
                try
                {
                    enabledState = IsLogEnabled(session) ? 1 : 0;
                }
                catch (Exception ex)
                {
                    Log.Warn("Could not check whether the PrintService Operational log is enabled: " + ex.Message);
                }
                bool enabled = enabledState != 0;
                string disabledMessage = "The PrintService Operational log is disabled on " + _settings.ServerDisplayName +
                    ", so new print jobs are not being recorded. Repair Print Monitor (Programs and Features), or run: " +
                    "wevtutil sl Microsoft-Windows-PrintService/Operational /e:true";
                int previousState;
                lock (_sync) { previousState = _logEnabled; _logEnabled = enabledState; }
                if (enabledState == 0 && previousState != 0)
                    Log.Warn(disabledMessage, EventIds.LogDisabled);
                else if (enabledState == 1 && previousState == 0)
                    Log.Info("The PrintService Operational log is enabled again; print jobs are being recorded.", EventIds.LogEnabled);

                long newest = NewestRecordId(session);
                long floorTicks = 0;
                if (newest < _lastRecordId)
                {
                    // The log was cleared or recreated: record IDs restarted. Re-read it, but skip
                    // anything at or before the last job already collected.
                    Log.Warn("Event log record IDs went backwards (" + newest + " < " + _lastRecordId +
                        "); the log was probably cleared. Re-reading it from the start.");
                    floorTicks = _lastEventTicks;
                    _lastRecordId = 0;
                }
                if (newest > _lastRecordId)
                {
                    if (_lastRecordId > 0) CheckForOverwrittenEvents(session);
                    ReadNew(session, floorTicks, newest);
                }

                lock (_sync)
                {
                    _lastSuccessUtc = DateTime.UtcNow;
                    _lastError = enabled ? null : disabledMessage;
                }
                if (_failing)
                {
                    _failing = false;
                    Log.Info("Reading print events from " + _settings.ServerDisplayName + " works again.", EventIds.CollectorRecovered);
                }
            }
            catch (Exception ex)
            {
                lock (_sync) { _lastError = "Reading print events from " + _settings.ServerDisplayName + " failed: " + ex.Message; }
                Log.Error("Reading print events from " + _settings.ServerDisplayName + " failed; retrying every " +
                    _settings.PollSeconds + " s", ex, EventIds.CollectorFailed);
                _failing = true;
            }
            finally
            {
                if (session != null) session.Dispose();
                lock (_sync)
                {
                    _lastPollUtc = DateTime.UtcNow;
                    _busy = false;
                }
            }
        }

        private void ReadNew(EventLogSession session, long floorTicks, long newest)
        {
            string xpath = "*[System[(EventID=307 or EventID=805) and EventRecordID > " +
                _lastRecordId.ToString(Inv) + "]]";
            EventLogQuery query = new EventLogQuery(LogName, PathType.LogName, xpath);
            if (session != null) query.Session = session;

            List<PrintJob> batch = new List<PrintJob>();
            long lastId = _lastRecordId;
            long lastTicks = _lastEventTicks;
            int total = 0, unreadable = 0;

            using (EventLogReader reader = new EventLogReader(query))
            {
                EventRecord rec;
                while (!_stopRequested && (rec = reader.ReadEvent()) != null)
                {
                    using (rec)
                    {
                        long rid = rec.RecordId.HasValue ? rec.RecordId.Value : 0;
                        long ticks = rec.TimeCreated.HasValue ? rec.TimeCreated.Value.ToUniversalTime().Ticks : DateTime.UtcNow.Ticks;
                        ticks -= ticks % TimeSpan.TicksPerMillisecond; // stored with millisecond precision
                        if (rid > lastId) lastId = rid;

                        if (floorTicks == 0 || ticks > floorTicks)
                        {
                            try
                            {
                                if (rec.Id == 805)
                                {
                                    int jobId;
                                    RenderInfo info = EventParser.ParseRender(rec.ToXml(), out jobId);
                                    if (info != null)
                                    {
                                        info.TimeUtcTicks = ticks;
                                        RememberRender(jobId, info);
                                    }
                                }
                                else if (rec.Id == 307)
                                {
                                    PrintJob job = EventParser.ParsePrinted(rec.ToXml());
                                    if (job != null && !_settings.IsIgnored(job.Printer) && !_store.Contains(ticks, rid))
                                    {
                                        job.TimeUtcTicks = ticks;
                                        job.RecordId = rid;
                                        ApplyRender(job);
                                        batch.Add(job);
                                        if (ticks > lastTicks) lastTicks = ticks;
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                // Log file only: the record number makes every message unique, so these would
                                // bypass the event log's hourly limit. One summary event is written below.
                                Log.Error("Skipped unreadable event record " + rid, ex, EventIds.None);
                                unreadable++;
                            }
                        }
                    }

                    if (batch.Count >= BatchSize)
                    {
                        total += batch.Count;
                        Commit(batch, lastId, lastTicks);
                        batch = new List<PrintJob>();
                    }
                }
            }

            // Every record up to "newest" has been seen, including ones that are not 307/805.
            if (!_stopRequested && newest > lastId) lastId = newest;
            total += batch.Count;
            Commit(batch, lastId, lastTicks);
            if (total > 0) Log.Info("Collected " + total + " print job(s); last event record " + lastId + ".");
            if (unreadable > 0)
            {
                Log.Info(unreadable + " print event(s) could not be read in this check.");
                // Fixed text, so a format change that breaks every event raises one alert an hour, not one per job.
                Log.Error("Some print events could not be read and were skipped, so those print jobs are not counted. " +
                    "The service log lists each one.", null, EventIds.EventsUnreadable);
            }
        }

        private void Commit(List<PrintJob> batch, long lastId, long lastTicks)
        {
            if (batch.Count > 0) _store.Append(batch);
            _lastRecordId = lastId;
            _lastEventTicks = lastTicks;
            lock (_sync) { _jobsCollected += batch.Count; }
            SaveState();
        }

        private void RememberRender(int jobId, RenderInfo info)
        {
            if (_render.Count > 20000)
            {
                List<int> stale = new List<int>();
                foreach (KeyValuePair<int, RenderInfo> kv in _render)
                {
                    if (info.TimeUtcTicks - kv.Value.TimeUtcTicks > RenderWindowTicks) stale.Add(kv.Key);
                }
                foreach (int k in stale) _render.Remove(k);
                if (_render.Count > 20000) _render.Clear();
            }
            _render[jobId] = info;
        }

        private void ApplyRender(PrintJob job)
        {
            RenderInfo info;
            if (!_render.TryGetValue(job.JobId, out info)) return;
            _render.Remove(job.JobId);
            if (Math.Abs(job.TimeUtcTicks - info.TimeUtcTicks) <= RenderWindowTicks)
            {
                job.Copies = info.Copies;
                job.Color = info.Color;
            }
        }

        // Record IDs are sequential, so if the oldest record left in the log is past the next one we
        // expected, the log wrapped and overwrote events before they were read (the service was stopped
        // too long, or the log is too small for the print volume). Those jobs cannot be recovered;
        // say so instead of showing silently low totals.
        private void CheckForOverwrittenEvents(EventLogSession session)
        {
            EventLogQuery q = new EventLogQuery(LogName, PathType.LogName);
            if (session != null) q.Session = session;
            long oldest;
            DateTime oldestTime;
            using (EventLogReader r = new EventLogReader(q))
            using (EventRecord e = r.ReadEvent())
            {
                if (e == null || !e.RecordId.HasValue) return;
                oldest = e.RecordId.Value;
                oldestTime = e.TimeCreated.HasValue ? e.TimeCreated.Value.ToLocalTime() : DateTime.Now;
            }
            if (oldest <= _lastRecordId + 1) return;

            string since = _lastEventTicks > 0
                ? new DateTime(_lastEventTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", Inv)
                : "the previous check";
            string message = "Print jobs between " + since + " and " + oldestTime.ToString("yyyy-MM-dd HH:mm", Inv) +
                " are missing: the PrintService Operational log overwrote " + (oldest - _lastRecordId - 1).ToString(Inv) +
                " event record(s) before Print Monitor read them. If this happens again, make the log bigger " +
                "(reinstall with EVENTLOGSIZEMB) or keep the service running.";
            Log.Warn(message, EventIds.JobsMissing);
            lock (_sync) { _lastWarning = message; }
        }

        private static bool IsLogEnabled(EventLogSession session)
        {
            using (EventLogConfiguration cfg = session == null
                ? new EventLogConfiguration(LogName)
                : new EventLogConfiguration(LogName, session))
            {
                return cfg.IsEnabled;
            }
        }

        private static long NewestRecordId(EventLogSession session)
        {
            EventLogQuery q = new EventLogQuery(LogName, PathType.LogName);
            q.ReverseDirection = true;
            if (session != null) q.Session = session;
            using (EventLogReader r = new EventLogReader(q))
            using (EventRecord e = r.ReadEvent())
            {
                return (e != null && e.RecordId.HasValue) ? e.RecordId.Value : 0;
            }
        }

        private void LoadState()
        {
            _lastRecordId = 0;
            _lastEventTicks = 0;
            if (!File.Exists(_statePath)) return;
            try
            {
                string server = null;
                long id = 0, ticks = 0;
                foreach (string raw in File.ReadAllLines(_statePath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim();
                    string val = raw.Substring(eq + 1).Trim();
                    if (key == "Server") server = val;
                    else if (key == "LastRecordId") long.TryParse(val, NumberStyles.Integer, Inv, out id);
                    else if (key == "LastEventUtcTicks") long.TryParse(val, NumberStyles.Integer, Inv, out ticks);
                }
                if (server != null && !string.Equals(server, _settings.ServerDisplayName, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Warn(_statePath + " belongs to " + server + "; reading the event log from the start.");
                    return;
                }
                _lastRecordId = id;
                _lastEventTicks = ticks;
            }
            catch (Exception ex)
            {
                Log.Error("Could not read " + _statePath + "; reading the event log from the start", ex);
            }
        }

        private void SaveState()
        {
            string text = "Server=" + _settings.ServerDisplayName + "\r\n" +
                "LastRecordId=" + _lastRecordId.ToString(Inv) + "\r\n" +
                "LastEventUtcTicks=" + _lastEventTicks.ToString(Inv) + "\r\n";
            string tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, text, Encoding.UTF8);
            if (File.Exists(_statePath)) File.Replace(tmp, _statePath, null);
            else File.Move(tmp, _statePath);
        }
    }
}
