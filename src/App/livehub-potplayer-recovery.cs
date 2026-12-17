using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

internal static partial class LiveHub
{
    [StructLayout(LayoutKind.Sequential)]
    private struct InputActivity { internal uint Size, Time; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref InputActivity value);

    private static uint? InputTime()
    {
        var value = new InputActivity { Size = (uint)Marshal.SizeOf(typeof(InputActivity)) };
        return GetLastInputInfo(ref value) ? (uint?)value.Time : null;
    }

    // No input contents are read. Any change to the input timestamp disarms
    // the entire episode, including the earlier proof that playback advanced.
    internal sealed class PotResumeWatch
    {
        private PlaybackReading previous;
        private long previousAt, outage = -1, paused = -1, lastAction = -1, acted;
        private int moving, renewed;

        private void Reset()
        {
            previous = null;
            moving = renewed = 0;
            outage = paused = -1;
        }

        internal bool Observe(long now, PlaybackReading next, bool idle)
        {
            if (!idle || next == null || next.Active != 1 || next.Connection <= acted
                || (lastAction >= 0 && now - lastAction < 60000)
                || next.At > now || now - next.At > 1500
                || (next.State != "streaming" && next.State != "connecting" && next.State != "retrying")
                || next.VideoAge < 0 || next.Writing >= 1000 || next.Duration <= 0 || next.Position < 0
                || (next.Mode != "paused" && next.Mode != "running"))
            {
                Reset();
                return false;
            }
            var old = previous;
            long elapsed = now - previousAt;
            previous = next;
            previousAt = now;
            if (old == null) return false;
            if (elapsed > 3000 || !next.Continues(old, elapsed) || Math.Abs(next.Duration - old.Duration) > 10000
                || (outage >= 0 && now - outage > 90000))
            {
                Reset();
                return false;
            }

            bool flow = next.FlowsAfter(old);
            if (moving >= 2 && next.VideoAge >= 3000 && next.Writing < 0 && outage < 0
                && (paused < 0 || now - paused <= 3000))
            {
                outage = now;
                renewed = 0;
            }
            if (next.Mode == "running")
            {
                if (paused >= 0) { Reset(); return false; }
                if (flow && next.Position != old.Position)
                {
                    moving++;
                    if (++renewed >= 2) outage = -1;
                }
                else renewed = 0;
                return false;
            }
            if (moving < 2 || next.Position <= 0 || Math.Abs(next.Duration - next.Position) > 350
                || (paused >= 0 && (next.Position != old.Position || next.Duration != old.Duration))
                || (paused >= 0 && outage < 0 && now - paused > 3000))
            {
                Reset();
                return false;
            }
            if (paused < 0) { paused = now; renewed = 0; }
            renewed = flow ? renewed + 1 : 0;
            if (outage < 0 || renewed < 3 || now - paused < 8000) return false;
            // Reserve before revalidation. Even an inconclusive dispatch is never retried on this connection.
            lastAction = now;
            acted = next.Connection;
            Reset();
            return true;
        }
    }

    private static bool CanResumePot(Target target)
    {
        try
        {
            string state = File.ReadAllText(SessionRelayStatePath(target)).Trim();
            return (state == "ONLINE" || state == "RECONNECTING") && ReadSessionRoomState(target) != RoomStateKind.Offline;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void WatchPotRecovery(Process player, long startTicks, Target target)
    {
        try
        {
            int pid = player.Id;
            var watch = new PotResumeWatch();
            uint? input = InputTime();
            while (!player.WaitForExit(1000))
            {
                long now = PlaybackMs();
                var r = ReadRelayFlow(target.SessionId);
                IntPtr window = FindPotPlayerWindow(pid);
                if (r == null || !ReadPotClock(window, pid, r) || !CanResumePot(target)) r = null;
                uint? current = InputTime();
                bool idle = current.HasValue && current == input && PlaybackMs() - now < 1000;
                input = current;
                if (!watch.Observe(PlaybackMs(), r, idle)) continue;

                var check = ReadRelayFlow(target.SessionId);
                if (check == null || check.Active != 1 || check.Connection != r.Connection || check.State != "streaming"
                    || check.VideoAge < 0 || check.VideoAge >= 2000 || check.SentAge < 0 || check.SentAge >= 2000
                    || check.Writing >= 1000 || !CanResumePot(target) || !ReadPotClock(window, pid, check)
                    || check.Mode != "paused" || check.Position != r.Position || check.Duration != r.Duration
                    || player.HasExited || player.StartTime.ToUniversalTime().Ticks != startTicks
                    || !IsPotPlayerWindow(window, pid) || PlaybackMs() - now >= 1000 || InputTime() != current) continue;
                bool sent = PotPlayerRefreshKey.ReopenPaused(window);
                BoundedLog.TryAppend(Path.Combine(LogsDirectory(), "playback-health.log"),
                    "potplayer unattended reopen queued=" + sent + " connection=" + r.Connection);
            }
        }
        catch (InvalidOperationException) { return; } // The owner may have closed the process handle.
        catch (System.ComponentModel.Win32Exception ex) { Diagnostics.Report("PotPlayer 断流监测", ex); }
    }
}
