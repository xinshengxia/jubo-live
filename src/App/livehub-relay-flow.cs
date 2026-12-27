using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;

internal static partial class LiveHub
{
    private sealed class RelayFirstAddress
    {
        private readonly long issued = Stopwatch.GetTimestamp();
        private string url;

        internal RelayFirstAddress(string initialUrl) { url = initialUrl; }

        internal string Take()
        {
            string candidate = Interlocked.Exchange(ref url, null);
            return Stopwatch.GetTimestamp() - issued <= Stopwatch.Frequency * 8 ? candidate : null;
        }
    }

    internal sealed class RelayOutputOwnership
    {
        private readonly object gate = new object();
        private readonly SortedDictionary<long, RelayFlow> connections = new SortedDictionary<long, RelayFlow>();
        private RelayFlow ended;

        internal readonly RelayStart Startup = new RelayStart();

        internal void WriteIfCurrent(long id, Action write)
        {
            lock (gate) { if (id == owner) write(); }
        }

        internal RelayFlow Counters(long id)
        {
            lock (gate) return connections[id];
        }

        internal string Frame(long now)
        {
            lock (gate)
            {
                RelayFlow flow = owner == 0 ? ended : connections[owner];
                return flow == null ? null : flow.Frame(now, connections.Count);
            }
        }
        private long serial, owner, publishedOwner;

        internal long Attach()
        {
            lock (gate)
            {
                long id = ++serial;
                connections.Add(id, new RelayFlow { Id = id });
                if (owner == 0) owner = id;
                return id;
            }
        }

        internal void Confirm(long id)
        {
            lock (gate)
            {
                if (!connections.ContainsKey(id)) return;
                connections[id].Confirmed = true;
                if (id > owner) owner = id;
            }
        }

        internal bool NeedsPublication(long id)
        {
            lock (gate) return id == owner && publishedOwner != owner;
        }

        internal void Publish(long id, bool changed, Action write)
        {
            lock (gate)
            {
                if (id != owner || (!changed && publishedOwner == owner)) return;
                write();
                publishedOwner = owner;
            }
        }

        internal void Detach(long id)
        {
            lock (gate)
            {
                RelayFlow flow;
                if (!connections.TryGetValue(id, out flow)) return;
                flow.Closed();
                connections.Remove(id);
                if (connections.Count == 0) ended = flow;
                if (owner != id) return;
                owner = 0;
                foreach (var entry in connections)
                {
                    if (owner == 0 || entry.Value.Confirmed)
                    {
                        owner = entry.Key;
                    }
                }
                publishedOwner = 0;
            }
        }
    }

    internal sealed class RelayTrackProgress
    {
        private readonly long[] last = { -1, -1 };
        private int singleCandidate = -1;

        // FLV flags describe possible tracks. Only carry a previously moving
        // track into the next response if that response still advertises it.
        // An empty probe or a duplicate timestamp must not retire its peer.
        internal byte Begin(byte flags)
        {
            singleCandidate = flags == 4 ? 0 : flags == 1 ? 1 : -1;
            int observed = (last[0] < 0 ? 0 : 4) | (last[1] < 0 ? 0 : 1);
            return (byte)(flags & observed);
        }

        internal int TrackFor(byte[] tag)
        {
            if (tag == null || tag.Length < 16 || FlvTagIsCodecHeader(tag)) return -1;
            if (((tag[1] << 16) | (tag[2] << 8) | tag[3]) == 0) return -1;
            return tag[0] == 8 ? 0 : tag[0] == 9 ? 1 : -1;
        }

        internal int Observe(byte[] tag)
        {
            int slot = TrackFor(tag);
            if (slot < 0) return -1;
            long timestamp = (uint)FlvTagTimestamp(tag);
            if (timestamp <= last[slot]) return -1;
            if (singleCandidate == slot) last[1 - slot] = -1;
            singleCandidate = -1;
            last[slot] = timestamp;
            return slot;
        }
    }

    // A read timeout only limits a single Read call. This timer aborts the
    // attempt even if bytes keep arriving without a playable media timeline.
    internal sealed class RelayMediaDeadline : IDisposable
    {
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly Func<bool> playerGone;
        private readonly Timer watchdog;
        private readonly object gate = new object();
        private readonly long[] last = { -1, -1 };
        private readonly long[] expected = { -1, -1 };
        private HttpWebRequest request;
        private bool arrived;
        private bool cancelled;
        internal bool MediaStalled { get; private set; }

        internal RelayMediaDeadline(Func<bool> playerGone)
        {
            this.playerGone = playerGone;
            watchdog = new Timer(Check, null, 250, 250);
        }

        internal void Headers(HttpWebRequest current)
        {
            lock (gate)
            {
                request = current;
                if (cancelled) current.Abort();
            }
        }

        internal void Expect(byte knownTracks)
        {
            lock (gate)
            {
                // The first PotPlayer probe can hand the same response back.
                // Do not inherit its partial playback evidence.
                long now = elapsed.ElapsedMilliseconds;
                arrived = false;
                last[0] = last[1] = -1;
                expected[0] = (knownTracks & 4) != 0 ? now : -1;
                expected[1] = (knownTracks & 1) != 0 ? now : -1;
            }
        }

        // Charge the media deadline to upstream time. The downstream socket
        // already has its own timeout. Keep checking for player exit throughout.
        internal void Send(RelayBody body, byte[] bytes, bool video)
        {
            lock (gate) elapsed.Stop();
            try { body.Send(bytes, video); }
            finally { lock (gate) elapsed.Start(); }
        }

        internal bool Advance(int track)
        {
            lock (gate)
            {
                arrived = true;
                long now = elapsed.ElapsedMilliseconds;
                last[track] = now;
                if (expected[track] < 0) expected[track] = now;
                return (expected[0] < 0 || (last[0] >= 0 && now - last[0] <= 3000))
                    && (expected[1] < 0 || (last[1] >= 0 && now - last[1] <= 3000));
            }
        }

        private void Check(object ignored)
        {
            lock (gate)
            {
                if (cancelled) return;
                long now = elapsed.ElapsedMilliseconds;
                MediaStalled = Stalled(now);
                if (!playerGone() && !relayTerminalOffline && !MediaStalled) return;
                cancelled = true;
                if (request != null) request.Abort();
            }
        }

        private bool Stalled(long now)
        {
            if (!arrived) return now >= 20000;
            for (int i = 0; i < last.Length; i++)
            {
                long latest = last[i] >= 0 ? last[i] : expected[i];
                if (latest >= 0 && now - latest >= 12000) return true;
            }
            return false;
        }

        public void Dispose()
        {
            watchdog.Dispose();
            lock (gate)
            {
                cancelled = true;
                if (request != null) request.Abort();
                request = null;
            }
        }

    }
}
