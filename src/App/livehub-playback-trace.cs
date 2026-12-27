using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

internal static partial class LiveHub
{
    // Owned by the launcher thread. Record observations, never account data,
    // titles, network addresses, window handles or raw command lines.
    internal sealed class PlaybackTrace
    {
        private struct Point
        {
            internal long At;
            internal string Data;
        }
        private readonly Queue<Point> recent = new Queue<Point>();
        private long marked = -1;
        private string incident;

        internal string Record(long now, PlaybackReading value, bool relayed)
        {
            if (recent.Count != 0 && recent.Peek().At > now) { recent.Clear(); marked = -1; }
            while (recent.Count >= 32 || (recent.Count > 0 && now - recent.Peek().At > 30000)) recent.Dequeue();
            string sample = value == null ? "?" : string.Format(CultureInfo.InvariantCulture,
                "{0}/p{1}/c{2}", value.Mode, value.Position, value.Cache);
            if (value != null && relayed)
                sample += string.Format(CultureInfo.InvariantCulture, "/{0}/v{1}/b{2}/w{3}/t{4}",
                    value.State, value.Video, value.Bytes, value.Writing, value.Timeouts);
            recent.Enqueue(new Point { At = now, Data = sample });
            if (marked < 0) return null;
            long elapsed = now - marked;
            if (elapsed < 0 || elapsed > 15000) { marked = -1; return null; }
            return "incident=" + incident + " after_ms=" + elapsed + " " + sample;
        }

        internal string Before(long now)
        {
            var line = new StringBuilder();
            foreach (var p in recent)
            {
                long elapsed = now - p.At;
                if (elapsed >= 0 && elapsed <= 30000)
                    line.Append(" -").Append(elapsed).Append(':').Append(p.Data);
            }
            return line.Length == 0 ? "none" : line.ToString();
        }

        internal void Mark(long now, string id) { marked = now; incident = id; }
    }
}
