// Print Monitor - minimal JSON writer (no external libraries).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PrintMonitor
{
    internal sealed class JsonWriter
    {
        private readonly StringBuilder _sb = new StringBuilder(4096);
        private readonly Stack<bool> _hasItems = new Stack<bool>();
        private bool _afterName;

        public override string ToString() { return _sb.ToString(); }

        public JsonWriter BeginObject() { BeforeValue(); _sb.Append('{'); _hasItems.Push(false); return this; }
        public JsonWriter EndObject() { _hasItems.Pop(); _sb.Append('}'); return this; }
        public JsonWriter BeginArray() { BeforeValue(); _sb.Append('['); _hasItems.Push(false); return this; }
        public JsonWriter EndArray() { _hasItems.Pop(); _sb.Append(']'); return this; }

        public JsonWriter Name(string name)
        {
            BeforeValue();
            AppendString(name);
            _sb.Append(':');
            _afterName = true;
            return this;
        }

        public JsonWriter Value(string s)
        {
            BeforeValue();
            if (s == null) _sb.Append("null"); else AppendString(s);
            return this;
        }

        public JsonWriter Value(long n) { BeforeValue(); _sb.Append(n.ToString(CultureInfo.InvariantCulture)); return this; }

        public JsonWriter Value(double d)
        {
            BeforeValue();
            if (double.IsNaN(d) || double.IsInfinity(d)) _sb.Append("null");
            else _sb.Append(Math.Round(d, 4).ToString("R", CultureInfo.InvariantCulture));
            return this;
        }

        public JsonWriter Value(bool b) { BeforeValue(); _sb.Append(b ? "true" : "false"); return this; }
        public JsonWriter Null() { BeforeValue(); _sb.Append("null"); return this; }

        // Dates as ISO-8601 UTC strings; DateTime.MinValue becomes null.
        public JsonWriter Utc(DateTime utc)
        {
            if (utc == DateTime.MinValue) return Null();
            return Value(DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        }

        public JsonWriter UtcTicks(long ticks)
        {
            if (ticks <= 0) return Null();
            return Utc(new DateTime(ticks, DateTimeKind.Utc));
        }

        public JsonWriter Prop(string name, string value) { return Name(name).Value(value); }
        public JsonWriter Prop(string name, long value) { return Name(name).Value(value); }
        public JsonWriter Prop(string name, double value) { return Name(name).Value(value); }
        public JsonWriter Prop(string name, bool value) { return Name(name).Value(value); }

        private void BeforeValue()
        {
            if (_afterName) { _afterName = false; return; }
            if (_hasItems.Count == 0) return;
            if (_hasItems.Peek()) _sb.Append(',');
            else { _hasItems.Pop(); _hasItems.Push(true); }
        }

        private void AppendString(string s)
        {
            _sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': _sb.Append("\\\""); break;
                    case '\\': _sb.Append("\\\\"); break;
                    case '\n': _sb.Append("\\n"); break;
                    case '\r': _sb.Append("\\r"); break;
                    case '\t': _sb.Append("\\t"); break;
                    case '<': _sb.Append("\\u003c"); break;
                    case '>': _sb.Append("\\u003e"); break;
                    case '&': _sb.Append("\\u0026"); break;
                    case '\u2028': _sb.Append("\\u2028"); break;
                    case '\u2029': _sb.Append("\\u2029"); break;
                    default:
                        if (c < ' ') _sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else _sb.Append(c);
                        break;
                }
            }
            _sb.Append('"');
        }
    }
}
