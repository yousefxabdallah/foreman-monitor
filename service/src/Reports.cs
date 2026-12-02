// Print Monitor - turns stored jobs into the JSON and CSV the dashboard uses.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;

namespace PrintMonitor
{
    internal sealed class ReportQuery
    {
        public DateTime FromDate;   // local date, inclusive
        public DateTime ToDate;     // local date, inclusive
        public long FromTicks;      // UTC ticks, inclusive
        public long ToTicks;        // UTC ticks, exclusive
        public string Printer;
        public string User;
        public string Computer;
        public string Text;

        public static ReportQuery Parse(NameValueCollection qs)
        {
            ReportQuery q = new ReportQuery();
            DateTime today = DateTime.Today;
            q.ToDate = ParseDate(qs["to"], today);
            q.FromDate = ParseDate(qs["from"], q.ToDate.AddDays(-29));
            if (q.FromDate > q.ToDate)
            {
                DateTime t = q.FromDate;
                q.FromDate = q.ToDate;
                q.ToDate = t;
            }
            if ((q.ToDate - q.FromDate).TotalDays > 3660) q.FromDate = q.ToDate.AddDays(-3660);
            q.Printer = Norm(qs["printer"]);
            q.User = Norm(qs["user"]);
            q.Computer = Norm(qs["computer"]);
            q.Text = Norm(qs["q"]);
            q.ComputeTicks();
            return q;
        }

        public ReportQuery PreviousPeriod()
        {
            int days = (int)(ToDate - FromDate).TotalDays + 1;
            ReportQuery p = new ReportQuery();
            p.ToDate = FromDate.AddDays(-1);
            p.FromDate = p.ToDate.AddDays(-(days - 1));
            p.Printer = Printer;
            p.User = User;
            p.Computer = Computer;
            p.ComputeTicks();
            return p;
        }

        public int Days { get { return (int)(ToDate - FromDate).TotalDays + 1; } }

        public bool Matches(PrintJob j)
        {
            if (Printer != null && !string.Equals(j.Printer, Printer, StringComparison.OrdinalIgnoreCase)) return false;
            if (User != null && !string.Equals(j.User, User, StringComparison.OrdinalIgnoreCase)) return false;
            if (Computer != null && !string.Equals(j.Computer, Computer, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        public bool MatchesText(PrintJob j)
        {
            if (Text == null) return true;
            return Has(j.Document, Text) || Has(j.User, Text) || Has(j.Computer, Text) || Has(j.Printer, Text);
        }

        private void ComputeTicks()
        {
            FromTicks = DateTime.SpecifyKind(FromDate, DateTimeKind.Local).ToUniversalTime().Ticks;
            ToTicks = DateTime.SpecifyKind(ToDate.AddDays(1), DateTimeKind.Local).ToUniversalTime().Ticks;
        }

        private static bool Has(string s, string part)
        {
            return s != null && s.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static DateTime ParseDate(string s, DateTime fallback)
        {
            DateTime d;
            if (!string.IsNullOrEmpty(s) && DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)
                && d.Year >= 2000 && d.Year <= 9000)
                return d.Date;
            return fallback.Date;
        }

        private static string Norm(string s)
        {
            if (s == null) return null;
            s = s.Trim();
            return s.Length == 0 ? null : s;
        }
    }

    internal sealed class Agg
    {
        public string Name;
        public long Pages;
        public long Jobs;
        public long ColorPages;
        public long LastTicks;
        public HashSet<string> Related = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public void Add(PrintJob j, string related)
        {
            Pages += j.TotalPages;
            Jobs++;
            if (j.Color == 1) ColorPages += j.TotalPages;
            if (j.TimeUtcTicks > LastTicks) LastTicks = j.TimeUtcTicks;
            if (!string.IsNullOrEmpty(related)) Related.Add(related);
        }
    }

    // UTC -> local time for runs of time-sorted jobs. DateTime.ToLocalTime looks up the time zone's
    // rules on every call; this looks them up once per UTC hour and reuses the offset, falling back
    // to ToLocalTime for any hour in which the offset changes (a DST switch). Not thread-safe: use
    // one per request.
    internal sealed class LocalClock
    {
        private long _hour = long.MinValue;
        private long _offset;
        private bool _steady;

        public DateTime ToLocal(long utcTicks)
        {
            long hour = utcTicks / TimeSpan.TicksPerHour;
            if (hour != _hour)
            {
                _hour = hour;
                long start = hour * TimeSpan.TicksPerHour;
                _offset = Offset(start);
                _steady = _offset == Offset(start + TimeSpan.TicksPerHour - 1);
            }
            return _steady
                ? new DateTime(utcTicks + _offset, DateTimeKind.Local)
                : new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
        }

        private static long Offset(long utcTicks)
        {
            return TimeZoneInfo.Local.GetUtcOffset(new DateTime(utcTicks, DateTimeKind.Utc)).Ticks;
        }
    }

    internal sealed class Reports
    {
        public static readonly string Version = typeof(Reports).Assembly.GetName().Version.ToString(3);
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly Settings _settings;
        private readonly JobStore _store;
        private readonly Inventory _inventory;
        private readonly Collector _collector;

        public Reports(Settings settings, JobStore store, Inventory inventory, Collector collector)
        {
            _settings = settings;
            _store = store;
            _inventory = inventory;
            _collector = collector;
        }

        private List<PrintJob> Select(ReportQuery q, bool applyText)
        {
            List<PrintJob> result = new List<PrintJob>();
            _store.Read(delegate(List<PrintJob> all)
            {
                for (int i = JobStore.LowerBound(all, q.FromTicks); i < all.Count; i++)
                {
                    PrintJob j = all[i];
                    if (j.TimeUtcTicks >= q.ToTicks) break;
                    if (q.Matches(j) && (!applyText || q.MatchesText(j))) result.Add(j);
                }
            });
            return result;
        }

        // Job and page totals for a range, without copying the jobs out.
        private void Totals(ReportQuery q, out long jobs, out long pages)
        {
            long j = 0, p = 0;
            _store.Read(delegate(List<PrintJob> all)
            {
                for (int i = JobStore.LowerBound(all, q.FromTicks); i < all.Count; i++)
                {
                    PrintJob job = all[i];
                    if (job.TimeUtcTicks >= q.ToTicks) break;
                    if (!q.Matches(job)) continue;
                    j++;
                    p += job.TotalPages;
                }
            });
            jobs = j;
            pages = p;
        }

        public string Status(string userName)
        {
            long oldest = 0, newest = 0;
            int count = 0, recent = 0, hidden = 0;
            _store.Read(delegate(List<PrintJob> all)
            {
                count = all.Count;
                if (count > 0)
                {
                    oldest = all[0].TimeUtcTicks;
                    newest = all[count - 1].TimeUtcTicks;
                }
                for (int i = count - 1; i >= 0 && recent < 100; i--, recent++)
                {
                    if (all[i].Document == JobStore.HiddenDocumentName) hidden++;
                }
            });

            JsonWriter w = new JsonWriter();
            w.BeginObject();
            w.Prop("version", Version);
            w.Prop("server", _settings.ServerDisplayName);
            w.Prop("signedInAs", userName ?? "");
            w.Name("now").Utc(DateTime.UtcNow);
            w.Prop("pollSeconds", _settings.PollSeconds);
            w.Prop("retentionDays", _settings.RetentionDays);
            w.Prop("pagesIncludeCopies", _settings.MultiplyPagesByCopies);
            w.Prop("loaded", _store.Loaded);
            w.Prop("collecting", _collector.Busy);
            w.Prop("jobsStored", count);
            w.Name("oldestJob").UtcTicks(oldest);
            w.Name("newestJob").UtcTicks(newest);
            int logEnabled = _collector.LogEnabled;
            w.Name("eventLogEnabled");
            if (logEnabled < 0) w.Null(); else w.Value(logEnabled == 1);
            w.Name("lastPoll").Utc(_collector.LastPollUtc);
            w.Name("lastSuccess").Utc(_collector.LastSuccessUtc);
            w.Prop("collectorError", _collector.LastError);
            w.Prop("collectorWarning", _collector.LastWarning);
            w.Prop("historyError", _store.LoadError);
            w.Name("inventoryRefreshed").Utc(_inventory.LastRefreshUtc);
            w.Prop("inventoryError", _inventory.LastError);
            w.Prop("printersOnServer", _inventory.Snapshot().Count);
            w.Prop("documentNamesHidden", recent >= 5 && hidden == recent);
            w.EndObject();
            return w.ToString();
        }

        public string Dashboard(ReportQuery q)
        {
            List<PrintJob> jobs = Select(q, false);
            long prevJobs, prevPages;
            Totals(q.PreviousPeriod(), out prevJobs, out prevPages);
            Dictionary<string, PrinterInfo> inventory = _inventory.Snapshot();
            LocalClock clock = new LocalClock();

            long pages = 0, bytes = 0, colorPages = 0, monoPages = 0;
            Dictionary<string, Agg> printers = new Dictionary<string, Agg>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Agg> users = new Dictionary<string, Agg>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Agg> computers = new Dictionary<string, Agg>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Agg> userComputers = new Dictionary<string, Agg>(StringComparer.OrdinalIgnoreCase);

            string bucket = q.Days <= 62 ? "day" : (q.Days <= 400 ? "week" : "month");
            List<DateTime> starts = new List<DateTime>();
            Dictionary<DateTime, int> index = new Dictionary<DateTime, int>();
            for (DateTime d = BucketStart(q.FromDate, bucket); d <= q.ToDate; d = NextBucket(d, bucket))
            {
                index[d] = starts.Count;
                starts.Add(d);
            }
            long[] trendPages = new long[starts.Count];
            long[] trendJobs = new long[starts.Count];
            long[] hourPages = new long[24];

            foreach (PrintJob j in jobs)
            {
                pages += j.TotalPages;
                bytes += j.Bytes;
                if (j.Color == 1) colorPages += j.TotalPages;
                else if (j.Color == 0) monoPages += j.TotalPages;

                Get(printers, j.Printer).Add(j, j.User);
                Get(users, j.User).Add(j, j.Printer);
                Get(computers, j.Computer).Add(j, j.User);
                if (j.Computer.Length > 0) Get(userComputers, j.User).Related.Add(j.Computer);

                DateTime local = clock.ToLocal(j.TimeUtcTicks);
                int slot;
                if (index.TryGetValue(BucketStart(local.Date, bucket), out slot))
                {
                    trendPages[slot] += j.TotalPages;
                    trendJobs[slot]++;
                }
                hourPages[local.Hour] += j.TotalPages;
            }

            // Printers on the server that printed nothing in the range are listed too
            // (unless the view is narrowed to one user or computer).
            if (q.User == null && q.Computer == null)
            {
                foreach (PrinterInfo p in inventory.Values)
                {
                    if (q.Printer != null && !string.Equals(p.Name, q.Printer, StringComparison.OrdinalIgnoreCase)) continue;
                    Get(printers, p.Name);
                }
            }

            JsonWriter w = new JsonWriter();
            w.BeginObject();

            w.Name("range").BeginObject();
            w.Prop("from", q.FromDate.ToString("yyyy-MM-dd", Inv));
            w.Prop("to", q.ToDate.ToString("yyyy-MM-dd", Inv));
            w.Prop("days", q.Days);
            w.Prop("bucket", bucket);
            w.EndObject();

            int activePrinters = 0;
            foreach (Agg a in printers.Values) if (a.Jobs > 0) activePrinters++;

            w.Name("summary").BeginObject();
            w.Prop("jobs", jobs.Count);
            w.Prop("pages", pages);
            w.Prop("bytes", bytes);
            w.Prop("activePrinters", activePrinters);
            w.Prop("printersOnServer", inventory.Count);
            w.Prop("users", users.Count);
            w.Prop("computers", computers.Count);
            w.Prop("colorPages", colorPages);
            w.Prop("monoPages", monoPages);
            w.Prop("previousJobs", prevJobs);
            w.Prop("previousPages", prevPages);
            w.EndObject();

            w.Name("trend").BeginArray();
            for (int i = 0; i < starts.Count; i++)
            {
                w.BeginObject();
                w.Prop("start", starts[i].ToString("yyyy-MM-dd", Inv));
                w.Prop("pages", trendPages[i]);
                w.Prop("jobs", trendJobs[i]);
                w.EndObject();
            }
            w.EndArray();

            w.Name("hours").BeginArray();
            for (int h = 0; h < 24; h++) w.Value(hourPages[h]);
            w.EndArray();

            w.Name("printers").BeginArray();
            foreach (Agg a in Sorted(printers))
            {
                PrinterInfo info;
                inventory.TryGetValue(a.Name, out info);
                w.BeginObject();
                w.Prop("name", a.Name);
                w.Prop("pages", a.Pages);
                w.Prop("jobs", a.Jobs);
                w.Prop("users", a.Related.Count);
                w.Prop("colorPages", a.ColorPages);
                w.Name("lastPrint").UtcTicks(a.LastTicks);
                w.Prop("onServer", info != null);
                if (info != null)
                {
                    w.Prop("share", info.ShareName);
                    w.Prop("location", info.Location);
                    w.Prop("comment", info.Comment);
                    w.Prop("driver", info.Driver);
                    w.Prop("port", info.Port);
                    w.Prop("status", info.Status);
                    w.Prop("problem", info.Problem);
                    w.Prop("queued", info.QueuedJobs);
                }
                w.EndObject();
            }
            w.EndArray();

            WriteTop(w, "users", users, 100, "printers", userComputers);
            WriteTop(w, "computers", computers, 100, "users", null);

            w.EndObject();
            return w.ToString();
        }

        // Newest first. Counts every match but copies out only the page it returns, so a wide
        // range does not allocate a list of every matching job on each refresh.
        public string Jobs(ReportQuery q, int limit)
        {
            List<PrintJob> page = new List<PrintJob>(Math.Min(limit, 1024));
            int total = 0;
            _store.Read(delegate(List<PrintJob> all)
            {
                int start = JobStore.LowerBound(all, q.FromTicks);
                for (int i = JobStore.LowerBound(all, q.ToTicks) - 1; i >= start; i--)
                {
                    PrintJob job = all[i];
                    if (!q.Matches(job) || !q.MatchesText(job)) continue;
                    total++;
                    if (page.Count < limit) page.Add(job);
                }
            });

            JsonWriter w = new JsonWriter();
            w.BeginObject();
            w.Prop("total", total);
            w.Name("items").BeginArray();
            foreach (PrintJob j in page)
            {
                w.BeginObject();
                w.Name("time").UtcTicks(j.TimeUtcTicks);
                w.Prop("printer", j.Printer);
                w.Prop("user", j.User);
                w.Prop("computer", j.Computer);
                w.Prop("document", j.Document);
                w.Prop("pages", j.Pages);
                w.Prop("copies", j.Copies);
                w.Prop("totalPages", j.TotalPages);
                w.Prop("color", j.Color);
                w.Prop("bytes", j.Bytes);
                w.Prop("jobId", j.JobId);
                w.EndObject();
            }
            w.EndArray();
            w.EndObject();
            return w.ToString();
        }

        public void WriteCsv(ReportQuery q, Stream output)
        {
            // Copied out first so the store is not locked while a slow client downloads.
            List<PrintJob> jobs = Select(q, true);
            LocalClock clock = new LocalClock();
            using (StreamWriter sw = new StreamWriter(output, new UTF8Encoding(true), 65536))
            {
                sw.Write("Time,Printer,User,Computer,Document,Pages,Copies,Total pages,Color,Size (bytes),Port,Job ID\r\n");
                foreach (PrintJob j in jobs)
                {
                    DateTime local = clock.ToLocal(j.TimeUtcTicks);
                    sw.Write(local.ToString("yyyy-MM-dd HH:mm:ss", Inv)); sw.Write(',');
                    sw.Write(Csv(j.Printer)); sw.Write(',');
                    sw.Write(Csv(j.User)); sw.Write(',');
                    sw.Write(Csv(j.Computer)); sw.Write(',');
                    sw.Write(Csv(j.Document)); sw.Write(',');
                    sw.Write(j.Pages.ToString(Inv)); sw.Write(',');
                    sw.Write(j.Copies.ToString(Inv)); sw.Write(',');
                    sw.Write(j.TotalPages.ToString(Inv)); sw.Write(',');
                    sw.Write(j.Color == 1 ? "Color" : (j.Color == 0 ? "Mono" : "")); sw.Write(',');
                    sw.Write(j.Bytes.ToString(Inv)); sw.Write(',');
                    sw.Write(Csv(j.Port)); sw.Write(',');
                    sw.Write(j.JobId.ToString(Inv)); sw.Write("\r\n");
                }
            }
        }

        private static void WriteTop(JsonWriter w, string name, Dictionary<string, Agg> map, int limit,
            string relatedName, Dictionary<string, Agg> secondary)
        {
            List<Agg> sorted = Sorted(map);
            w.Name(name).BeginObject();
            w.Prop("total", sorted.Count);
            w.Name("items").BeginArray();
            for (int i = 0; i < sorted.Count && i < limit; i++)
            {
                Agg a = sorted[i];
                w.BeginObject();
                w.Prop("name", a.Name);
                w.Prop("pages", a.Pages);
                w.Prop("jobs", a.Jobs);
                w.Prop(relatedName, a.Related.Count);
                if (secondary != null)
                {
                    Agg s;
                    if (secondary.TryGetValue(a.Name, out s)) w.Prop("computers", s.Related.Count);
                }
                w.Name("lastPrint").UtcTicks(a.LastTicks);
                w.EndObject();
            }
            w.EndArray();
            w.EndObject();
        }

        private static List<Agg> Sorted(Dictionary<string, Agg> map)
        {
            List<Agg> list = new List<Agg>(map.Values);
            list.Sort(delegate(Agg a, Agg b)
            {
                int c = b.Pages.CompareTo(a.Pages);
                if (c != 0) return c;
                c = b.Jobs.CompareTo(a.Jobs);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        private static Agg Get(Dictionary<string, Agg> map, string key)
        {
            if (key == null) key = "";
            Agg a;
            if (!map.TryGetValue(key, out a))
            {
                a = new Agg();
                a.Name = key;
                map[key] = a;
            }
            return a;
        }

        private static DateTime BucketStart(DateTime d, string bucket)
        {
            d = d.Date;
            if (bucket == "week") return d.AddDays(-(((int)d.DayOfWeek + 6) % 7)); // Monday
            if (bucket == "month") return new DateTime(d.Year, d.Month, 1);
            return d;
        }

        private static DateTime NextBucket(DateTime d, string bucket)
        {
            if (bucket == "week") return d.AddDays(7);
            if (bucket == "month") return d.AddMonths(1);
            return d.AddDays(1);
        }

        private static readonly char[] CsvSpecial = { ',', '"', '\r', '\n' };

        // Quotes a CSV cell and neutralises spreadsheet formulas in user-controlled text.
        private static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            char first = s[0];
            if (first == '=' || first == '+' || first == '-' || first == '@' || first == '\t' || first == '\r')
                s = "'" + s;
            if (s.IndexOfAny(CsvSpecial) >= 0 || char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[s.Length - 1]))
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
    }
}
