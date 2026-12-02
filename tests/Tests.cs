// Print Monitor automated tests. Run: dotnet run --project tests -c Release (exit code 0 = all passed).
// A minimal runner with no test framework, to match the service's no-external-libraries approach.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace PrintMonitor
{
    internal static class Tests
    {
        private static int _tests, _failedTests, _failedChecks;
        private static bool _currentFailed;
        private static readonly List<string> TempDirs = new List<string>();

        private static int Main()
        {
            string originalTz = Environment.GetEnvironmentVariable("TZ");
            // US Eastern time, so date-range and DST code paths are exercised. Linux and macOS switch zones
            // per process; Windows ignores TZ, so CI sets the machine's zone first (tzutil).
            SetZone("America/New_York");
            if (!IsUsEastern())
            {
                Console.Error.WriteLine("These tests need US Eastern time. On Windows run: tzutil /s \"Eastern Standard Time\"");
                return 2;
            }
            try
            {
                Run("EventParser reads event 307 (document printed)", Event307);
                Run("EventParser rejects 307 without a printer", Event307NoPrinter);
                Run("EventParser reads event 805 (copies, color)", Event805);
                Run("JobStore round-trips jobs through disk", StoreRoundTrip);
                Run("JobStore keeps jobs sorted when appended out of order", StoreOutOfOrder);
                Run("JobStore drops lines written twice", StoreDuplicates);
                Run("JobStore survives a line cut short by power loss", StoreTruncatedLine);
                Run("JobStore skips an unreadable history file and reports it", StoreUnreadableFile);
                Run("JobStore retention on load and while running", StoreRetention);
                Run("JobStore.Contains finds stored records only", StoreContains);
                Run("ReportQuery default range, swapped dates, clamp, previous period", QueryRanges);
                Run("Reports.Jobs matches a reference filter (newest first, paged)", ReportsJobs);
                Run("Reports.Dashboard totals, trend and previous period are consistent", ReportsDashboard);
                Run("Reports.WriteCsv escapes cells and neutralises formulas", ReportsCsv);
                Run("Reports.Status is valid JSON with the warning fields", ReportsStatus);
                Run("JsonWriter escapes strings safely for HTML and JSON", JsonEscaping);
                Run("Settings.Load parses, clamps and matches ignore patterns", SettingsLoad);
                Run("LocalClock equals ToLocalTime across DST in several zones", LocalClockZones);
                Run("Log writes warnings and errors to the event log, once an hour each", LogEvents);
                Run("Dashboard URL and Start-menu shortcut contents", DashboardUrl);
                Run("Every event ID is documented in the README", EventIdsDocumented);
            }
            finally
            {
                SetZone(originalTz);
                foreach (string d in TempDirs)
                {
                    try { Directory.Delete(d, true); } catch { }
                }
            }

            Console.WriteLine();
            Console.WriteLine(_failedTests == 0
                ? "All " + _tests + " tests passed."
                : _failedTests + " of " + _tests + " tests failed (" + _failedChecks + " failed checks).");
            return _failedTests == 0 ? 0 : 1;
        }

        // ---------- runner ----------

        private static void Run(string name, Action test)
        {
            _tests++;
            _currentFailed = false;
            try { test(); }
            catch (Exception ex) { Fail("threw " + ex); }
            if (_currentFailed) _failedTests++;
            Console.WriteLine((_currentFailed ? "FAIL " : "PASS ") + name);
        }

        private static void Fail(string message)
        {
            _currentFailed = true;
            _failedChecks++;
            Console.WriteLine("     " + message);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) Fail(what);
        }

        private static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                Fail(what + ": expected <" + expected + ">, got <" + actual + ">");
        }

        // Linux and macOS read TZ, so zones can be switched within one run. Windows can't: returns false.
        private static bool CanSwitchZones { get { return !OperatingSystem.IsWindows(); } }

        private static void SetZone(string zone)
        {
            if (!CanSwitchZones) return;
            Environment.SetEnvironmentVariable("TZ", zone);
            TimeZoneInfo.ClearCachedData();
        }

        private static bool IsUsEastern()
        {
            TimeZoneInfo z = TimeZoneInfo.Local;
            return z.GetUtcOffset(new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc)) == TimeSpan.FromHours(-5)
                && z.GetUtcOffset(new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc)) == TimeSpan.FromHours(-4);
        }

        private static string NewDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "printmonitor-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            TempDirs.Add(d);
            return d;
        }

        private static PrintJob Job(long utcTicks, long recordId, string printer = "HP-1", string user = "alice",
            string document = "Print Document", int pages = 1, int copies = 1, int color = -1, string computer = "PC1")
        {
            PrintJob j = new PrintJob();
            j.TimeUtcTicks = utcTicks - utcTicks % TimeSpan.TicksPerMillisecond;
            j.RecordId = recordId;
            j.JobId = (int)(recordId % 500);
            j.Printer = printer;
            j.User = user;
            j.Computer = computer;
            j.Document = document;
            j.Port = "IP_10.0.0.5";
            j.Bytes = 1000 * pages;
            j.Pages = pages;
            j.Copies = copies;
            j.Color = color;
            return j;
        }

        private static List<PrintJob> All(JobStore store)
        {
            List<PrintJob> copy = null;
            store.Read(delegate(List<PrintJob> all) { copy = new List<PrintJob>(all); });
            return copy;
        }

        private static ReportQuery Query(string from, string to, string key = null, string value = null)
        {
            NameValueCollection qs = new NameValueCollection();
            if (from != null) qs["from"] = from;
            if (to != null) qs["to"] = to;
            if (key != null) qs[key] = value;
            return ReportQuery.Parse(qs);
        }

        private static string Ymd(DateTime d)
        {
            return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        // A store with 4000 jobs spread over the last 90 days, plus the matching Reports.
        private static Reports SampleReports(out List<PrintJob> jobs, out JobStore store)
        {
            string dir = NewDir();
            store = new JobStore(dir, true);
            Random rnd = new Random(42);
            string[] printers = { "HP-1", "Canon-2", "Xerox-3" };
            string[] users = { "alice", "bob", "carol", "dave" };
            jobs = new List<PrintJob>();
            long now = DateTime.UtcNow.Ticks;
            for (int i = 0; i < 4000; i++)
            {
                long t = now - (long)rnd.Next(0, 90 * 24 * 60) * TimeSpan.TicksPerMinute;
                jobs.Add(Job(t, i + 1, printers[rnd.Next(3)], users[rnd.Next(4)],
                    rnd.Next(5) == 0 ? "Budget " + i + ".xlsx" : JobStore.HiddenDocumentName,
                    rnd.Next(1, 12), rnd.Next(1, 4), rnd.Next(-1, 2), "PC" + rnd.Next(6)));
            }
            jobs.Sort(JobTimeComparer.Instance);
            store.Append(jobs);
            Settings settings = Settings.Load(Path.Combine(dir, "missing.ini"), dir);
            return new Reports(settings, store, new Inventory(settings), new Collector(settings, store));
        }

        // ---------- EventParser ----------
        // The XML below has the shape of PrintService/Operational events (System + UserData). The parser
        // matches elements by local name, so these tests cover its logic, not Windows' exact schema.

        private const string EventNs = "http://schemas.microsoft.com/win/2004/08/events/event";
        private const string SpoolerNs = "http://manifests.microsoft.com/win/2005/08/windows/printing/spooler/core/events";

        private static string Event(int id, string userData)
        {
            return "<Event xmlns=\"" + EventNs + "\"><System><EventID>" + id + "</EventID></System>" +
                "<UserData>" + userData + "</UserData></Event>";
        }

        private static void Event307()
        {
            string xml = Event(307, "<DocumentPrinted xmlns=\"" + SpoolerNs + "\">" +
                "<Param1>42</Param1><Param2>Q3\tbudget\n.xlsx</Param2><Param3>alice</Param3><Param4>\\\\PC01</Param4>" +
                "<Param5>HP-1</Param5><Param6>IP_10.0.0.5</Param6><Param7>123456</Param7><Param8>3</Param8></DocumentPrinted>");
            PrintJob j = EventParser.ParsePrinted(xml);
            Check(j != null, "parsed");
            Equal(42, j.JobId, "JobId");
            Equal("Q3 budget .xlsx", j.Document, "tabs and newlines in the document name become spaces");
            Equal("alice", j.User, "User");
            Equal("PC01", j.Computer, "leading backslashes removed from the computer name");
            Equal("HP-1", j.Printer, "Printer");
            Equal("IP_10.0.0.5", j.Port, "Port");
            Equal(123456L, j.Bytes, "Bytes");
            Equal(3, j.Pages, "Pages");
        }

        private static void Event307NoPrinter()
        {
            string xml = Event(307, "<DocumentPrinted><Param1>1</Param1><Param2>x</Param2></DocumentPrinted>");
            Check(EventParser.ParsePrinted(xml) == null, "a 307 event without Param5 (printer) is ignored");
            Check(EventParser.ParsePrinted("") == null, "empty XML is ignored");
        }

        private static void Event805()
        {
            int jobId;
            RenderInfo r = EventParser.ParseRender(Event(805,
                "<RenderJobDiag><JobId>42</JobId><Color>2</Color><Copies>3</Copies></RenderJobDiag>"), out jobId);
            Equal(42, jobId, "JobId");
            Equal(3, r.Copies, "Copies");
            Equal(1, r.Color, "Color 2 (DMCOLOR_COLOR) means color");

            r = EventParser.ParseRender(Event(805, "<RenderJobDiag><JobId>1</JobId><Color>1</Color><Copies>0</Copies></RenderJobDiag>"), out jobId);
            Equal(0, r.Color, "Color 1 (DMCOLOR_MONOCHROME) means mono");
            Equal(1, r.Copies, "0 copies counts as 1");

            r = EventParser.ParseRender(Event(805, "<RenderJobDiag><JobId>1</JobId><Copies>20000</Copies></RenderJobDiag>"), out jobId);
            Equal(-1, r.Color, "missing color is unknown");
            Equal(9999, r.Copies, "copies are capped at 9999");

            Check(EventParser.ParseRender(Event(805, "<RenderJobDiag><Copies>2</Copies></RenderJobDiag>"), out jobId) == null,
                "805 without JobId is ignored");
        }

        // ---------- JobStore ----------

        private static void StoreRoundTrip()
        {
            string dir = NewDir();
            JobStore store = new JobStore(dir, true);
            long t1 = new DateTime(2026, 1, 31, 23, 59, 59, 123, DateTimeKind.Utc).Ticks;
            long t2 = new DateTime(2026, 2, 1, 0, 0, 0, 7, DateTimeKind.Utc).Ticks;
            PrintJob a = Job(t1, 10, document: "Tab\there\r\nnewline", pages: 3, copies: 2, color: 1);
            PrintJob b = Job(t2, 11, printer: "Canon-2", user: "bob", pages: 5);
            store.Append(new List<PrintJob> { a, b });

            Check(File.Exists(Path.Combine(dir, "jobs", "jobs-2026-01.tsv")), "January file written");
            Check(File.Exists(Path.Combine(dir, "jobs", "jobs-2026-02.tsv")), "February file written (months split by UTC)");

            JobStore reloaded = new JobStore(dir, true);
            reloaded.Load(36500);
            List<PrintJob> all = All(reloaded);
            Equal(2, all.Count, "job count");
            PrintJob ra = all[0];
            Equal(t1, ra.TimeUtcTicks, "time to the millisecond");
            Equal(10L, ra.RecordId, "RecordId");
            Equal("Tab here  newline", ra.Document, "tabs and newlines never break the TSV format");
            Equal(3, ra.Pages, "Pages");
            Equal(2, ra.Copies, "Copies");
            Equal(6, ra.TotalPages, "TotalPages = pages x copies");
            Equal(1, ra.Color, "Color");
            Equal("Canon-2", all[1].Printer, "second job's printer");
            Check(reloaded.Loaded && reloaded.LoadError == null, "loaded without errors");

            JobStore noMultiply = new JobStore(dir, false);
            noMultiply.Load(36500);
            Equal(3, All(noMultiply)[0].TotalPages, "MultiplyPagesByCopies=false counts pages once");
        }

        private static void StoreOutOfOrder()
        {
            JobStore store = new JobStore(NewDir(), true);
            long t = DateTime.UtcNow.Ticks;
            store.Append(new List<PrintJob> { Job(t, 3) });
            store.Append(new List<PrintJob> { Job(t - TimeSpan.TicksPerHour, 1), Job(t - TimeSpan.TicksPerMinute, 2) });
            List<PrintJob> all = All(store);
            Equal("1,2,3", string.Join(",", all.Select(j => j.RecordId)), "sorted by time");
        }

        private static void StoreDuplicates()
        {
            string dir = NewDir();
            JobStore store = new JobStore(dir, true);
            long t = DateTime.UtcNow.Ticks;
            List<PrintJob> batch = new List<PrintJob> { Job(t, 1), Job(t, 2) };
            store.Append(batch);
            store.Append(new List<PrintJob> { Job(t, 1), Job(t, 2) }); // as if a batch were retried
            JobStore reloaded = new JobStore(dir, true);
            reloaded.Load(30);
            Equal(2, All(reloaded).Count, "duplicate lines are dropped on load");
        }

        private static void StoreTruncatedLine()
        {
            string dir = NewDir();
            long t = DateTime.UtcNow.Ticks;
            string file = Path.Combine(dir, "jobs", "jobs-" + new DateTime(t, DateTimeKind.Utc).ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".tsv");
            JobStore store = new JobStore(dir, true);
            store.Append(new List<PrintJob> { Job(t - TimeSpan.TicksPerMinute, 1) });
            File.AppendAllText(file, "2026-01-01T00:00:00.000Z\t2\t2\tHP-1\tal"); // cut off mid-line, no newline
            store.Append(new List<PrintJob> { Job(t, 3) });

            JobStore reloaded = new JobStore(dir, true);
            reloaded.Load(30);
            Equal("1,3", string.Join(",", All(reloaded).Select(j => j.RecordId)), "the job after the cut line is kept");
        }

        private static void StoreUnreadableFile()
        {
            string dir = NewDir();
            JobStore store = new JobStore(dir, true);
            store.Append(new List<PrintJob> { Job(DateTime.UtcNow.Ticks, 1) });
            // A history file that is listed but cannot be opened: on Windows one held open exclusively
            // (as another program might), elsewhere a link to nothing.
            string bad = Path.Combine(dir, "jobs", "jobs-2000-01.tsv");
            FileStream locked = null;
            if (OperatingSystem.IsWindows()) locked = new FileStream(bad, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            else File.CreateSymbolicLink(bad, Path.Combine(dir, "missing"));

            JobStore reloaded = new JobStore(dir, true);
            try { reloaded.Load(36500); }
            finally { if (locked != null) locked.Dispose(); }
            Check(reloaded.Loaded, "loading finishes");
            Equal(1, All(reloaded).Count, "jobs from the readable file are kept");
            Check(reloaded.LoadError != null && reloaded.LoadError.StartsWith("1 stored history file"),
                "LoadError names the problem: " + reloaded.LoadError);
        }

        private static void StoreRetention()
        {
            string dir = NewDir();
            JobStore store = new JobStore(dir, true);
            DateTime now = DateTime.UtcNow;
            PrintJob old = Job(now.AddDays(-400).Ticks, 1);
            PrintJob recent = Job(now.AddDays(-10).Ticks, 2);
            store.Append(new List<PrintJob> { old, recent });
            string oldFile = Path.Combine(dir, "jobs", "jobs-" + now.AddDays(-400).ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".tsv");
            Check(File.Exists(oldFile), "old month file exists before retention");

            JobStore reloaded = new JobStore(dir, true);
            reloaded.Load(365);
            Equal(1, All(reloaded).Count, "Load skips jobs older than RetentionDays");

            store.ApplyRetention(365);
            Equal("2", string.Join(",", All(store).Select(j => j.RecordId)), "ApplyRetention drops old jobs from memory");
            Check(!File.Exists(oldFile), "ApplyRetention deletes month files entirely before the cutoff");
        }

        private static void StoreContains()
        {
            JobStore store = new JobStore(NewDir(), true);
            PrintJob j = Job(DateTime.UtcNow.Ticks, 7);
            store.Append(new List<PrintJob> { j });
            Check(store.Contains(j.TimeUtcTicks, 7), "stored record found");
            Check(!store.Contains(j.TimeUtcTicks, 8), "other record ID at the same time not found");
            Check(!store.Contains(j.TimeUtcTicks + 1, 7), "same record ID at another time not found");
        }

        // ---------- ReportQuery ----------

        private static void QueryRanges()
        {
            ReportQuery q = Query(null, null);
            Equal(DateTime.Today, q.ToDate, "default 'to' is today");
            Equal(DateTime.Today.AddDays(-29), q.FromDate, "default range is 30 days");
            Equal(30, q.Days, "Days");

            q = Query("2026-03-10", "2026-03-01");
            Equal(new DateTime(2026, 3, 1), q.FromDate, "swapped dates are put in order (from)");
            Equal(new DateTime(2026, 3, 10), q.ToDate, "swapped dates are put in order (to)");

            q = Query("2000-01-01", "2026-01-01");
            Equal(3661, q.Days, "ranges are capped at 3660 days back from 'to'");

            q = Query("2026-03-08", "2026-03-08"); // the US spring-forward day: 23 hours long
            Equal(23L * TimeSpan.TicksPerHour, q.ToTicks - q.FromTicks, "a DST day is 23 hours of UTC time");

            ReportQuery p = Query("2026-03-01", "2026-03-10", "printer", "HP-1").PreviousPeriod();
            Equal(new DateTime(2026, 2, 19), p.FromDate, "previous period starts the same length earlier");
            Equal(new DateTime(2026, 2, 28), p.ToDate, "previous period ends the day before");
            Equal("HP-1", p.Printer, "previous period keeps filters");

            Check(Query("garbage", "2026-13-45").ToDate == DateTime.Today, "invalid dates fall back to defaults");
        }

        // ---------- Reports ----------

        private static void ReportsJobs()
        {
            List<PrintJob> jobs;
            JobStore store;
            Reports reports = SampleReports(out jobs, out store);
            string from = Ymd(DateTime.Today.AddDays(-30)), to = Ymd(DateTime.Today);
            string[][] filters = { new string[0], new[] { "printer", "HP-1" }, new[] { "user", "BOB" }, new[] { "q", "budget" }, new[] { "q", "nothing-matches" } };
            foreach (string[] f in filters)
            {
                foreach (int limit in new[] { 1, 200, 5000 })
                {
                    ReportQuery q = Query(from, to, f.Length > 0 ? f[0] : null, f.Length > 0 ? f[1] : null);
                    List<PrintJob> expected = jobs.Where(j => j.TimeUtcTicks >= q.FromTicks && j.TimeUtcTicks < q.ToTicks && q.Matches(j) && q.MatchesText(j))
                        .Reverse().ToList();
                    using (JsonDocument doc = JsonDocument.Parse(reports.Jobs(q, limit)))
                    {
                        string label = (f.Length > 0 ? f[0] + "=" + f[1] : "no filter") + ", limit " + limit;
                        Equal(expected.Count, doc.RootElement.GetProperty("total").GetInt32(), label + ": total");
                        List<JsonElement> items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
                        Equal(Math.Min(limit, expected.Count), items.Count, label + ": items returned");
                        bool same = true;
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (items[i].GetProperty("jobId").GetInt32() != expected[i].JobId ||
                                items[i].GetProperty("time").GetString() != new DateTime(expected[i].TimeUtcTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
                                same = false;
                        }
                        Check(same, label + ": items are the newest matches, newest first");
                    }
                }
            }
        }

        private static void ReportsDashboard()
        {
            List<PrintJob> jobs;
            JobStore store;
            Reports reports = SampleReports(out jobs, out store);
            foreach (int days in new[] { 7, 30, 90 })
            {
                ReportQuery q = Query(Ymd(DateTime.Today.AddDays(-(days - 1))), Ymd(DateTime.Today), "printer", "HP-1");
                List<PrintJob> inRange = jobs.Where(j => j.TimeUtcTicks >= q.FromTicks && j.TimeUtcTicks < q.ToTicks && q.Matches(j)).ToList();
                ReportQuery p = q.PreviousPeriod();
                List<PrintJob> previous = jobs.Where(j => j.TimeUtcTicks >= p.FromTicks && j.TimeUtcTicks < p.ToTicks && p.Matches(j)).ToList();
                using (JsonDocument doc = JsonDocument.Parse(reports.Dashboard(q)))
                {
                    JsonElement s = doc.RootElement.GetProperty("summary");
                    string label = days + " days";
                    Equal(inRange.Count, s.GetProperty("jobs").GetInt32(), label + ": jobs");
                    Equal(inRange.Sum(j => (long)j.TotalPages), s.GetProperty("pages").GetInt64(), label + ": pages");
                    Equal(inRange.Where(j => j.Color == 1).Sum(j => (long)j.TotalPages), s.GetProperty("colorPages").GetInt64(), label + ": color pages");
                    Equal(previous.Count, s.GetProperty("previousJobs").GetInt32(), label + ": previous-period jobs");
                    Equal(previous.Sum(j => (long)j.TotalPages), s.GetProperty("previousPages").GetInt64(), label + ": previous-period pages");
                    long trend = doc.RootElement.GetProperty("trend").EnumerateArray().Sum(e => e.GetProperty("pages").GetInt64());
                    long hours = doc.RootElement.GetProperty("hours").EnumerateArray().Sum(e => e.GetInt64());
                    Equal(inRange.Sum(j => (long)j.TotalPages), trend, label + ": trend buckets add up to the total");
                    Equal(inRange.Sum(j => (long)j.TotalPages), hours, label + ": hour-of-day buckets add up to the total");
                    Equal(inRange.Select(j => j.User).Distinct(StringComparer.OrdinalIgnoreCase).Count(), s.GetProperty("users").GetInt32(), label + ": users");
                }
            }
        }

        private static void ReportsCsv()
        {
            JobStore store = new JobStore(NewDir(), true);
            store.Append(new List<PrintJob>
            {
                Job(DateTime.UtcNow.Ticks, 1, user: "smith, john", document: "=HYPERLINK(\"http://x\")", pages: 2, copies: 3, color: 1),
                Job(DateTime.UtcNow.Ticks + 1, 2, document: "-2+3"),
                Job(DateTime.UtcNow.Ticks + 2, 3, document: " leading space")
            });
            Settings settings = Settings.Load("missing.ini", ".");
            Reports reports = new Reports(settings, store, new Inventory(settings), new Collector(settings, store));
            MemoryStream ms = new MemoryStream();
            reports.WriteCsv(Query(Ymd(DateTime.Today.AddDays(-1)), Ymd(DateTime.Today.AddDays(1))), ms);
            byte[] bytes = ms.ToArray();
            Check(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "UTF-8 BOM so Excel reads names correctly");
            string[] lines = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            Equal(4, lines.Length, "header plus three rows");
            Check(lines[0].StartsWith("Time,Printer,User,Computer,Document,Pages"), "header");
            Check(lines[1].Contains(",\"smith, john\","), "cells with commas are quoted: " + lines[1]);
            Check(lines[1].Contains(",\"'=HYPERLINK(\"\"http://x\"\")\","), "formulas are neutralised and quotes doubled: " + lines[1]);
            Check(lines[1].Contains(",2,3,6,Color,"), "pages, copies, total, color: " + lines[1]);
            Check(lines[2].Contains(",'-2+3,"), "a leading minus is neutralised: " + lines[2]);
            Check(lines[3].Contains(",\" leading space\","), "leading whitespace is kept by quoting: " + lines[3]);
        }

        private static void ReportsStatus()
        {
            List<PrintJob> jobs;
            JobStore store;
            Reports reports = SampleReports(out jobs, out store);
            using (JsonDocument doc = JsonDocument.Parse(reports.Status("CONTOSO\\alice")))
            {
                JsonElement r = doc.RootElement;
                Equal("CONTOSO\\alice", r.GetProperty("signedInAs").GetString(), "signedInAs");
                Equal(jobs.Count, r.GetProperty("jobsStored").GetInt32(), "jobsStored");
                Equal(JsonValueKind.Null, r.GetProperty("collectorWarning").ValueKind, "no collector warning");
                Equal(JsonValueKind.Null, r.GetProperty("historyError").ValueKind, "no history error");
                Equal(JsonValueKind.Null, r.GetProperty("eventLogEnabled").ValueKind, "event log state unknown before the first poll");
            }
        }

        // ---------- JsonWriter ----------

        private static void JsonEscaping()
        {
            string nasty = "a\"b\\c</script><img src=x>&\u2028\u2029\n\r\t\u0001é漢";
            JsonWriter w = new JsonWriter();
            w.BeginObject().Prop("s", nasty).Prop("n", 12345678901L).Prop("b", true).Name("nul").Null()
             .Name("arr").BeginArray().Value(1L).Value("x").EndArray().EndObject();
            string json = w.ToString();
            Check(json.IndexOf('<') < 0 && json.IndexOf('>') < 0 && json.IndexOf('&') < 0, "no raw < > & in output: " + json);
            Check(json.IndexOf('\u2028') < 0 && json.IndexOf('\u2029') < 0, "line separators escaped");
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                Equal(nasty, doc.RootElement.GetProperty("s").GetString(), "string round-trips");
                Equal(12345678901L, doc.RootElement.GetProperty("n").GetInt64(), "long");
                Equal(2, doc.RootElement.GetProperty("arr").GetArrayLength(), "array");
            }
        }

        // ---------- Settings ----------

        private static void SettingsLoad()
        {
            string dir = NewDir();
            string ini = Path.Combine(dir, "PrintMonitor.ini");
            File.WriteAllText(ini,
                "; comment\r\n[section]\r\nPrintServer=\\\\PRINTSRV01\r\nPort=99999\r\nAllowedGroups=BUILTIN\\Administrators; CONTOSO\\Print Admins ,\r\n" +
                "Authentication=none\r\nPollSeconds=1\r\nRetentionDays=0\r\nMultiplyPagesByCopies=no\r\nIgnorePrinters=Microsoft*, Fax?, Exact Name\r\n");
            Settings s = Settings.Load(ini, dir);
            Equal("PRINTSRV01", s.PrintServer, "leading backslashes removed from PrintServer");
            Check(!s.IsLocalServer, "a named remote server is not local");
            Equal(65535, s.Port, "Port clamped to 65535");
            Equal("BUILTIN\\Administrators|CONTOSO\\Print Admins", string.Join("|", s.AllowedGroups), "AllowedGroups split on , and ; and trimmed");
            Check(!s.WindowsAuth, "Authentication=none turns sign-in off");
            Equal(5, s.PollSeconds, "PollSeconds clamped to at least 5");
            Equal(1, s.RetentionDays, "RetentionDays clamped to at least 1");
            Check(!s.MultiplyPagesByCopies, "MultiplyPagesByCopies=no");
            Check(s.IsIgnored("Microsoft Print to PDF"), "* wildcard");
            Check(s.IsIgnored("fax1"), "? wildcard, case-insensitive");
            Check(!s.IsIgnored("Fax12"), "? matches exactly one character");
            Check(s.IsIgnored("exact name") && !s.IsIgnored("Exact Name 2"), "plain names match whole names only");
            Check(!s.IsIgnored("HP-1"), "other printers are recorded");

            Settings d = Settings.Load(Path.Combine(dir, "missing.ini"), dir);
            Equal(8088, d.Port, "defaults when the file is missing");
            Check(d.WindowsAuth && d.IsLocalServer && d.AllowedGroups.Length == 1, "safe defaults: Windows sign-in, local server, Administrators only");
            Check(d.IsIgnored("OneNote for Windows 10"), "default ignore list");
        }

        // ---------- Log ----------

        private static void LogEvents()
        {
            List<string> events = new List<string>();
            Action<System.Diagnostics.EventLogEntryType, int, string> original = Log.EventSink;
            Log.EventSink = delegate(System.Diagnostics.EventLogEntryType type, int id, string text) { events.Add(type + "/" + id + "/" + text); };
            try
            {
                Log.Init(NewDir(), false, true);
                Log.Info("routine message");
                Equal(0, events.Count, "plain info stays in the log file");

                Log.Warn("disk nearly full");
                Log.Warn("disk nearly full");
                Equal(1, events.Count, "the same warning twice raises one event");
                Check(events[0].StartsWith("Warning/2000/disk nearly full"), "default warning ID 2000: " + events[0]);

                Log.Warn("disk nearly full", EventIds.JobsMissing);
                Equal(2, events.Count, "the same text under another ID is a separate event");

                Log.Error("Reading print events failed", new InvalidOperationException("RPC server unavailable"), EventIds.CollectorFailed);
                Log.Error("Reading print events failed", new InvalidOperationException("RPC server unavailable"), EventIds.CollectorFailed);
                Log.Error("Reading print events failed", new InvalidOperationException("Access denied"), EventIds.CollectorFailed);
                Equal(4, events.Count, "a repeated error is throttled, a different cause is not");
                Check(events[2].StartsWith("Error/1001/") && events[2].Contains("InvalidOperationException: RPC server unavailable"),
                    "error carries its ID and exception: " + events[2]);

                Log.Info("works again", EventIds.CollectorRecovered);
                Check(events.Count == 5 && events[4].StartsWith("Information/3001/"), "info with an ID is written");

                Log.EventSink = delegate { throw new InvalidOperationException("event log unavailable"); };
                Log.Warn("still fine");
                Check(true, "an event log failure does not throw");
            }
            finally
            {
                Log.EventSink = original;
                Log.Init(null, false, false);
            }
        }

        // Monitoring rules are written from the README table, so it must list every ID the service uses.
        private static void EventIdsDocumented()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "README.md"))) dir = Path.GetDirectoryName(dir);
            Check(dir != null, "README.md found above " + AppContext.BaseDirectory);
            if (dir == null) return;
            string readme = File.ReadAllText(Path.Combine(dir, "README.md"));
            int count = 0;
            foreach (System.Reflection.FieldInfo f in typeof(EventIds).GetFields())
            {
                int id = (int)f.GetValue(null);
                if (id == EventIds.None) continue;
                count++;
                Check(readme.Contains("| " + id + " |"), "README alert table has no row for event " + id + " (EventIds." + f.Name + ")");
            }
            Check(count >= 10, "found the event IDs by reflection (" + count + ")");
        }

        private static void DashboardUrl()
        {
            Equal("http://printsrv01:8088/", Settings.BuildDashboardUrl(false, "PRINTSRV01", 8088), "HTTP");
            Equal("https://printsrv01.contoso.com:8443/", Settings.BuildDashboardUrl(true, "PRINTSRV01.contoso.com", 8443), "HTTPS");
            Settings s = Settings.Load("missing.ini", ".");
            Equal("http://" + Environment.MachineName.ToLowerInvariant() + ":8088/", s.DashboardUrl(), "default settings use the short machine name");
            Equal("[InternetShortcut]\r\nURL=http://printsrv01:8088/\r\nIconFile=C:\\Program Files\\PrintMonitor\\PrintMonitor.ico\r\nIconIndex=0\r\n",
                Settings.DashboardShortcut("http://printsrv01:8088/", "C:\\Program Files\\PrintMonitor\\PrintMonitor.ico"),
                "Start-menu shortcut is a web link with the installed icon");
        }

        // ---------- LocalClock ----------

        private static void LocalClockZones()
        {
            // Every 7 minutes through two years, in zones with northern and southern DST, a 30-minute
            // DST shift (Lord Howe) and a fractional offset without DST (Kolkata).
            string[] zones = CanSwitchZones
                ? new[] { "America/New_York", "Europe/London", "Australia/Sydney", "Australia/Lord_Howe", "Asia/Kolkata", "UTC" }
                : new[] { TimeZoneInfo.Local.Id }; // Windows: the machine's zone only
            long start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            long end = new DateTime(2028, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            long step = 7 * TimeSpan.TicksPerMinute;
            foreach (string zone in zones)
            {
                SetZone(zone);
                LocalClock clock = new LocalClock();
                int mismatches = 0;
                for (long t = start; t < end; t += step)
                {
                    if (clock.ToLocal(t).Ticks != new DateTime(t, DateTimeKind.Utc).ToLocalTime().Ticks) mismatches++;
                }
                Equal(0, mismatches, zone + " mismatches");
            }
            SetZone("America/New_York");
        }
    }
}
