// Print Monitor - one printed document (from PrintService event 307, enriched by event 805).
using System;
using System.Xml.Linq;

namespace PrintMonitor
{
    internal sealed class PrintJob
    {
        public long TimeUtcTicks;
        public long RecordId;
        public int JobId;
        public string Printer = "";
        public string User = "";
        public string Computer = "";
        public string Document = "";
        public string Port = "";
        public long Bytes;
        public int Pages;          // pages as reported by the spooler (one copy)
        public int Copies = 1;     // from event 805 when available
        public int Color = -1;     // -1 unknown, 0 monochrome, 1 color (from event 805)
        public int TotalPages;     // Pages x Copies (or Pages, per settings)

        public void ComputeTotal(bool multiplyByCopies)
        {
            int copies = Copies < 1 ? 1 : Copies;
            long total = multiplyByCopies ? (long)Pages * copies : Pages;
            if (total < 0) total = 0;
            TotalPages = total > int.MaxValue ? int.MaxValue : (int)total;
        }
    }

    internal sealed class RenderInfo
    {
        public int Copies;
        public int Color;
        public long TimeUtcTicks;
    }

    // Parses the XML of PrintService/Operational events. Elements are matched by local
    // name so namespace differences between Windows versions do not matter.
    internal static class EventParser
    {
        // Event 307: "Document N, <doc> owned by <user> on <\\computer> was printed on <printer>
        // through port <port>. Size in bytes: N. Pages printed: N."
        // UserData/DocumentPrinted/Param1..Param8 = JobId, Document, User, Computer, Printer, Port, Bytes, Pages.
        public static PrintJob ParsePrinted(string xml)
        {
            XElement data = UserData(xml);
            if (data == null) return null;

            PrintJob job = new PrintJob();
            job.JobId = ToInt(Child(data, "Param1"));
            job.Document = Clean(Child(data, "Param2"));
            job.User = Clean(Child(data, "Param3"));
            job.Computer = Clean(Child(data, "Param4")).TrimStart('\\');
            job.Printer = Clean(Child(data, "Param5"));
            job.Port = Clean(Child(data, "Param6"));
            job.Bytes = ToLong(Child(data, "Param7"));
            job.Pages = ToInt(Child(data, "Param8"));
            if (job.Printer.Length == 0) return null;
            return job;
        }

        // Event 805: UserData/RenderJobDiag with JobId, Copies and Color (1 = mono, 2 = color).
        public static RenderInfo ParseRender(string xml, out int jobId)
        {
            jobId = 0;
            XElement data = UserData(xml);
            if (data == null) return null;
            string id = Child(data, "JobId");
            if (id == null) return null;
            jobId = ToInt(id);

            RenderInfo info = new RenderInfo();
            info.Copies = ToInt(Child(data, "Copies"));
            if (info.Copies < 1) info.Copies = 1;
            if (info.Copies > 9999) info.Copies = 9999;
            int color = ToInt(Child(data, "Color"));
            info.Color = color == 2 ? 1 : (color == 1 ? 0 : -1);
            return info;
        }

        private static XElement UserData(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            XDocument doc = XDocument.Parse(xml);
            foreach (XElement e in doc.Root.Elements())
            {
                if (e.Name.LocalName == "UserData" || e.Name.LocalName == "EventData") return e;
            }
            return null;
        }

        private static string Child(XElement root, string localName)
        {
            foreach (XElement e in root.Descendants())
            {
                if (e.Name.LocalName == localName) return e.Value;
            }
            return null;
        }

        private static string Clean(string s)
        {
            if (s == null) return "";
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private static int ToInt(string s)
        {
            long v = ToLong(s);
            if (v > int.MaxValue) return int.MaxValue;
            if (v < int.MinValue) return int.MinValue;
            return (int)v;
        }

        private static long ToLong(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            long v;
            return long.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out v) ? v : 0;
        }
    }
}
