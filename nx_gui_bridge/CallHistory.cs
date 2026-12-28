using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace NxMcp.GuiBridge
{
    internal sealed class CallHistory
    {
        internal struct Row
        {
            public string SessionId;
            public int Id;
            public string Name;
            public string Phase;
            public bool TimedOut;
            public bool Attention;
            public long Milliseconds;
        }

        internal sealed class Entry
        {
            private readonly Stopwatch elapsed = Stopwatch.StartNew();
            private readonly CallHistory history;
            private Row row;

            internal Entry(CallHistory history, int id, string method)
            {
                this.history = history;
                row.SessionId = history.sessionId;
                row.Id = id;
                row.Phase = "Queued";
                row.Name = method.Length <= 48 && method.StartsWith("nx_", StringComparison.Ordinal)
                    && System.Text.RegularExpressions.Regex.IsMatch(method, @"\Anx_[a-z0-9_]+\z")
                    ? method : "Unknown command";
            }

            internal void Update(string phase)
            {
                lock (history.entries)
                {
                    if (!elapsed.IsRunning) return;
                    row.Phase = phase;
                    if (phase == "Unknown") row.TimedOut = true;
                    if (phase != "Waiting" && phase != "Running" && phase != "Unknown")
                    {
                        elapsed.Stop();
                        if (row.Name != "nx_status" && !row.Name.StartsWith("nx_list_", StringComparison.Ordinal) &&
                            row.Name != "nx_inspect_box" && row.Name != "nx_inspect_volume" &&
                            row.Name != "nx_inspect_distance")
                            history.revision++;
                    }
                    row.Attention = row.TimedOut || (!elapsed.IsRunning && phase != "Completed");
                }
            }

            internal Row Read()
            {
                row.Milliseconds = elapsed.ElapsedMilliseconds;
                return row;
            }

            internal bool Finished { get { return !elapsed.IsRunning; } }
        }

        private readonly List<Entry> entries = new List<Entry>();
        private readonly string sessionId = Guid.NewGuid().ToString("N");
        private int sequence;
        private int revision;

        // A hint to refresh the panel only. Manual NX edits are outside this history.
        internal int Revision { get { lock (entries) return revision; } }

        internal void ClearFinished()
        {
            lock (entries) entries.RemoveAll(entry => entry.Finished);
        }

        internal string Diagnostics()
        {
            int pending = 0, unknown = 0, completed = 0, failed = 0, late = 0;
            foreach (Row row in Snapshot())
            {
                switch (row.Phase)
                {
                    case "Queued": case "Waiting": case "Running": pending++; break;
                    case "Unknown": unknown++; break;
                    case "Completed": completed++; break;
                    default: failed++; break;
                }
                if (row.TimedOut && row.Phase != "Unknown") late++;
            }
            return string.Format("bridge=csharp_gui\r\npending={0}\r\nunknown={1}\r\ncompleted={2}\r\nfailed={3}\r\nlate={4}",
                pending, unknown, completed, failed, late);
        }

        internal Entry Begin(string method)
        {
            lock (entries)
            {
                var entry = new Entry(this, ++sequence, method);
                entries.Insert(0, entry);
                if (entries.Count > 30) entries.RemoveAt(30);
                return entry;
            }
        }

        internal Row[] Snapshot(bool errorsOnly = false)
        {
            lock (entries)
            {
                var rows = entries.ConvertAll(e => e.Read());
                if (errorsOnly) rows.RemoveAll(r => !r.Attention);
                return rows.ToArray();
            }
        }
    }
}
