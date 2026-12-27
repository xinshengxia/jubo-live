using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static partial class LiveHub
{
    // The launcher, watcher and relay use the same system performance counter.
    private static long PlaybackMs()
    {
        long ticks = Stopwatch.GetTimestamp();
        return ticks / Stopwatch.Frequency * 1000 + (ticks % Stopwatch.Frequency) * 1000 / Stopwatch.Frequency;
    }

    // One object per authenticated response. Never hold the gate across socket or disk IO.
    internal sealed class RelayFlow
    {
        private readonly object gate = new object();
        private long video, bytes, videoAt = -1, sentAt = -1, pendingAt = -1, last, longest, timeouts;
        private bool pendingVideo;
        private string state = "connecting";
        internal bool Confirmed;
        internal long Id;

        internal void State(string value) { lock (gate) state = value; }

        internal void Begin(long now, bool hasVideo)
        {
            lock (gate)
            {
                pendingAt = now;
                pendingVideo = hasVideo;
                if (hasVideo) { video++; videoAt = now; }
            }
        }

        internal void Complete(long now, int length, string failure)
        {
            lock (gate)
            {
                last = Math.Max(0, now - pendingAt);
                longest = Math.Max(longest, last);
                pendingAt = -1;
                if (failure != null)
                {
                    if (failure == "timeout") timeouts++;
                    state = failure;
                    return;
                }
                sentAt = now;
                bytes += length;
                // 重连后元数据先到，上一段视频的累计计数不能证明画面已恢复。
                if (pendingVideo) state = "streaming";
            }
        }

        internal void Closed()
        {
            lock (gate)
                if (state != "timeout" && state != "write-error" && state != "waiting" && state != "ended")
                    state = "disconnected";
        }

        internal string Frame(long now, int count)
        {
            lock (gate)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "v1 {0} {1} {2} {3} {4} {5} {6} {7} {8} {9} {10} {11}\n",
                    Math.Max(now, Math.Max(videoAt, Math.Max(sentAt, pendingAt))),
                    count, Id, state, video, bytes, videoAt, sentAt, pendingAt, last, longest, timeouts);
            }
        }
    }

    // HTTP/1.1 chunk boundaries do not delimit upstream segments. All media counters
    // exclude framing, including the final empty chunk at a clean end of response.
    internal sealed class RelayBody
    {
        private static readonly byte[] Trailer = { 13, 10 };
        private static readonly byte[] End = { 48, 13, 10, 13, 10 };
        private readonly byte[] prefix = new byte[10];
        private readonly Stream stream;
        private readonly bool chunks;
        private readonly RelayFlow flow;
        private bool failed;

        internal RelayBody(Stream output, bool chunked, RelayFlow counters)
        {
            stream = output;
            chunks = chunked;
            flow = counters;
            prefix[8] = 13;
            prefix[9] = 10;
        }

        internal void Headers()
        {
            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nServer: live-hub\r\nContent-Type: video/x-flv\r\n"
                + (chunks ? "Transfer-Encoding: chunked\r\n" : "")
                + "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
            stream.Write(head, 0, head.Length);
        }

        internal void Send(byte[] data, bool video)
        {
            if (data.Length == 0) return;
            flow.Begin(PlaybackMs(), video);
            try
            {
                if (chunks)
                {
                    int index = 8;
                    for (int size = data.Length; size != 0; size >>= 4)
                        prefix[--index] = (byte)"0123456789abcdef"[size & 15];
                    stream.Write(prefix, index, prefix.Length - index);
                }
                stream.Write(data, 0, data.Length);
                if (chunks) stream.Write(Trailer, 0, Trailer.Length);
                flow.Complete(PlaybackMs(), data.Length, null);
            }
            catch (Exception ex)
            {
                failed = true;
                var socket = ex.GetBaseException() as SocketException;
                bool timeout = socket != null && (socket.SocketErrorCode == SocketError.TimedOut
                    || socket.SocketErrorCode == SocketError.WouldBlock);
                flow.Complete(PlaybackMs(), 0, timeout ? "timeout" : "write-error");
                throw;
            }
        }

        internal void Finish()
        {
            if (chunks && !failed) stream.Write(End, 0, End.Length);
        }
    }

    // Never infer an exit from a short disconnect. A custom launcher can
    // hand off playback to a second process without owning a PotPlayer window.
    // In that case preserve the normal unregistered idle/reconnect policy.
    private sealed class PotRelayLifetime
    {
        private bool windowSeen;
        private long quietSince = -1;

        internal bool? Observe(bool ownsWindow, bool? exited, bool hasClients, long now)
        {
            if (ownsWindow && exited == false) windowSeen = true;
            if (!windowSeen || !exited.HasValue) return null;
            if (!exited.Value || hasClients)
            {
                quietSince = -1;
                return null;
            }
            if (quietSince < 0 || now < quietSince) quietSince = now;
            return now - quietSince >= 2000;
        }

        internal bool WindowSeen { get { return windowSeen; } }
    }

    // The relay owns the flow frame. A separate tail is used only once by the
    // launcher. No media, title, URL or credentials enter the mapping.
    // Sampling on the accept loop also covers a stalled upstream read or write.
    private sealed class RelayChannel : IDisposable
    {
        private const int Capacity = 512;
        // Preserve the entire original frame for old readers. The tail holds
        // the relay PID, then the published player PID and its creation time.
        private const int PlayerPid = Capacity + 4, PlayerCreated = Capacity + 8;
        private const int PlayerKind = Capacity + 16, TotalCapacity = Capacity + 20;
        private MemoryMappedFile mapping;
        private MemoryMappedViewAccessor view;
        private int revision;
        private SafeWaitHandle player;
        private bool watchUnavailable;
        private readonly string statePath;
        private int watchedPid;
        private long nextMediaCheck;
        private PotRelayLifetime pot;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeWaitHandle process, out long created, out long exited,
            out long kernel, out long user);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

        private static string Name(string id) { return @"Local\JuboLive-Cs-Flow1-" + id; }

        internal RelayChannel(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            if (!string.IsNullOrEmpty(RuntimeDir))
                statePath = SessionRoomStatePath(new Target { SessionId = sessionId });
            try
            {
                mapping = MemoryMappedFile.CreateNew(Name(sessionId), TotalCapacity);
                view = mapping.CreateViewAccessor();
                using (var relay = Process.GetCurrentProcess()) view.Write(Capacity, relay.Id);
            }
            catch (IOException ex) { Dispose(); Diagnostics.Report("创建中转计数", ex); }
            catch (UnauthorizedAccessException ex) { Dispose(); Diagnostics.Report("共享中转计数", ex); }
        }

        internal static void RegisterMpv(Target target, Process process)
        {
            Register(target, process, false);
        }

        internal static void RegisterPotPlayer(Target target, Process process)
        {
            Register(target, process, true);
        }

        private static void Register(Target target, Process process, bool potPlayer)
        {
            Process relay = target.PendingRelay;
            if (!target.Relayed || relay == null || string.IsNullOrEmpty(target.SessionId)) return;
            try
            {
                if (relay.HasExited) return;
                using (var map = MemoryMappedFile.OpenExisting(Name(target.SessionId), MemoryMappedFileRights.ReadWrite))
                using (var writer = map.CreateViewAccessor(0, TotalCapacity, MemoryMappedFileAccess.ReadWrite))
                {
                    if (writer.ReadInt32(Capacity) != relay.Id || writer.ReadInt32(PlayerPid) != 0) return;
                    writer.Write(PlayerCreated, process.HasExited ? 0L : process.StartTime.ToFileTimeUtc());
                    writer.Write(PlayerKind, potPlayer ? 1 : 0);
                    Thread.MemoryBarrier();
                    writer.Write(PlayerPid, process.Id); // Commit only after the timestamp is visible.
                }
            }
            catch (Exception ex) { Diagnostics.Report("登记中转播放器", ex); }
        }

        // Keep a read-only handle so PID reuse cannot attach this session
        // to a later process. Missing evidence keeps the idle policy.
        internal bool? RegisteredPlayerExited()
        {
            if (view == null || watchUnavailable) return null;
            if (player == null)
            {
                int pid = view.ReadInt32(PlayerPid);
                if (pid <= 0) return null;
                Thread.MemoryBarrier();
                if (pot == null && view.ReadInt32(PlayerKind) == 1) pot = new PotRelayLifetime();
                long expected = view.ReadInt64(PlayerCreated);
                if (expected == 0) return true;
                const uint synchronize = 0x00100000, queryLimited = 0x1000;
                var candidate = OpenProcess(synchronize | queryLimited, false, pid);
                if (candidate.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    candidate.Dispose();
                    if (error == 87) return true; // PID no longer exists.
                    watchUnavailable = true;
                    return null;
                }
                long created, exited, kernel, user;
                if (!GetProcessTimes(candidate, out created, out exited, out kernel, out user))
                {
                    candidate.Dispose();
                    watchUnavailable = true;
                    return null;
                }
                if (created != expected) { candidate.Dispose(); return true; }
                player = candidate;
                watchedPid = pid;
            }
            uint state = WaitForSingleObject(player, 0);
            if (state == 0) return true;
            if (state == 258) // WAIT_TIMEOUT: a live window may have switched files.
            {
                if (pot != null) return false;
                long now = PlaybackMs();
                if (now < nextMediaCheck) return false;
                nextMediaCheck = now + 1000;
                return MpvDetached(statePath, watchedPid);
            }
            player.Dispose();
            player = null;
            watchUnavailable = true;
            return null;
        }

        internal bool? ShouldStop(bool hasClients, long now)
        {
            bool? exited = RegisteredPlayerExited();
            if (pot == null) return exited;
            bool ownsWindow = !pot.WindowSeen && exited == false && FindPotPlayerWindow(watchedPid) != IntPtr.Zero
                && WaitForSingleObject(player, 0) == 258;
            return pot.Observe(ownsWindow, exited, hasClients, now);
        }

        internal void Write(RelayOutputOwnership ownership, long now)
        {
            if (view == null) return;
            string frame = ownership.Frame(now);
            if (frame == null) return;
            byte[] data = Encoding.ASCII.GetBytes(frame);
            if (data.Length > Capacity - 8) return;
            // Odd while being overwritten. An overlapping reader discards the
            // entire observation rather than combining two different samples.
            view.Write(0, unchecked(++revision));
            Thread.MemoryBarrier();
            view.Write(4, data.Length);
            view.WriteArray(8, data, 0, data.Length);
            Thread.MemoryBarrier();
            view.Write(0, unchecked(++revision));
        }

        internal static string Read(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return null;
            try
            {
                using (var map = MemoryMappedFile.OpenExisting(Name(sessionId), MemoryMappedFileRights.Read))
                using (var reader = map.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.Read))
                {
                    int before = reader.ReadInt32(0);
                    if (before == 0 || (before & 1) != 0) return null;
                    Thread.MemoryBarrier();
                    int size = reader.ReadInt32(4);
                    if (size < 1 || size > Capacity - 8) return null;
                    byte[] data = new byte[size];
                    if (reader.ReadArray(8, data, 0, size) != size) return null;
                    Thread.MemoryBarrier();
                    return before == reader.ReadInt32(0) ? Encoding.ASCII.GetString(data) : null;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public void Dispose()
        {
            if (player != null) { player.Dispose(); player = null; }
            if (view != null) { view.Dispose(); view = null; }
            if (mapping != null) { mapping.Dispose(); mapping = null; }
        }
    }

    private static PlaybackReading ParseRelayFlow(string text, long now)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 384 || !text.EndsWith("\n", StringComparison.Ordinal)) return null;
        string[] fields = text.Substring(0, text.Length - 1).Split(' ');
        if (fields.Length != 13 || fields[0] != "v1") return null;
        long[] value = new long[fields.Length];
        for (int i = 1; i < fields.Length; i++)
        {
            if (i == 4) continue;
            if (!long.TryParse(fields[i], NumberStyles.AllowLeadingSign, MetricCulture, out value[i])
                || value[i] < (i >= 7 && i <= 9 ? -1 : 0)) return null;
        }
        long at = value[1];
        if (at > now || now - at > 2000 || value[3] == 0 || value[7] > at || value[8] > at || value[9] > at) return null;
        string state = fields[4];
        switch (state)
        {
            case "streaming": case "retrying": case "connecting": case "waiting": case "ended":
            case "timeout": case "write-error": case "disconnected": break;
            default: return null;
        }
        return new PlaybackReading {
            At = at, Active = value[2], Connection = value[3], State = state, Video = value[5], Bytes = value[6],
            VideoAge = value[7] < 0 ? -1 : now - value[7], SentAge = value[8] < 0 ? -1 : now - value[8],
            Writing = value[9] < 0 ? -1 : now - value[9], LastWrite = value[10], MaxWrite = value[11], Timeouts = value[12]
        };
    }

    private static PlaybackReading ReadRelayFlow(string sessionId)
    {
        string text = RelayChannel.Read(sessionId);
        var latest = text == null ? null : ParseRelayFlow(text, PlaybackMs());
        // Do not fall back to an older, unambiguous slot during a player probe.
        if (latest == null || latest.Active > 1 || (latest.Active == 0) != latest.Disconnected) return null;
        return latest;
    }
}
