using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

internal static partial class LiveHub
{
    private static readonly CultureInfo MetricCulture = CultureInfo.InvariantCulture;
    private const string PotUnavailable = "A-V —  ·  丢帧 解码 — / 输出 —  ·  缓存 —（PotPlayer 未提供）";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder buffer, int capacity);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, UIntPtr command, IntPtr arg, uint flags, uint timeout, out UIntPtr result);

    private delegate bool PotWindowVisitor(IntPtr window, IntPtr context);
    [DllImport("user32.dll", EntryPoint = "EnumWindows")]
    private static extern bool EnumPotWindows(PotWindowVisitor visit, IntPtr context);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint PotWindowOwner(IntPtr window, out uint processId);

    private static bool IsPotPlayerWindow(IntPtr window, int pid)
    {
        if (window == IntPtr.Zero) return false;
        uint owner;
        PotWindowOwner(window, out owner);
        if (owner != (uint)pid) return false;
        var name = new StringBuilder(64);
        if (GetClassNameW(window, name, name.Capacity) == 0) return false;
        string cls = name.ToString();
        return cls == "PotPlayer64" || cls == "PotPlayer";
    }

    private static IntPtr FindPotPlayerWindow(int pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumPotWindows(delegate(IntPtr window, IntPtr context)
        {
            if (!IsPotPlayerWindow(window, pid)) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static bool TryReadPotStatus(IntPtr window, out ulong status)
    {
        UIntPtr value;
        bool success = SendMessageTimeoutW(window, 0x400, (UIntPtr)0x5006, IntPtr.Zero, 2, 25, out value) != IntPtr.Zero;
        status = value.ToUInt64();
        return success && status <= 2;
    }

    private static bool ReadPotClock(IntPtr window, int pid, PlaybackReading result)
    {
        ulong status, after;
        UIntPtr position, duration;
        if (!IsPotPlayerWindow(window, pid) || !TryReadPotStatus(window, out status) || status == 0
            || !IsPotPlayerWindow(window, pid)
            || SendMessageTimeoutW(window, 0x400, (UIntPtr)0x5004, IntPtr.Zero, 2, 25, out position) == IntPtr.Zero
            || position.ToUInt64() > int.MaxValue) return false;
        if (IsPotPlayerWindow(window, pid)
            && SendMessageTimeoutW(window, 0x400, (UIntPtr)0x5002, IntPtr.Zero, 2, 25, out duration) != IntPtr.Zero
            && duration.ToUInt64() > 0 && duration.ToUInt64() <= int.MaxValue)
            result.Duration = (long)duration.ToUInt64();
        if (!IsPotPlayerWindow(window, pid) || !TryReadPotStatus(window, out after) || after != status) return false;
        result.Mode = status == 1 ? "paused" : "running";
        result.Position = (long)position.ToUInt64();
        result.Generation = window.ToInt64();
        return true;
    }

    // A positive position can be carried over from the initial seek. Require
    // two fresh, advancing readings from the same playback window. A pause is
    // never treated as an error or permission to switch to another stream.
    internal sealed class PotProgressGate
    {
        private long previousWindow, previousPosition, previousTime;

        internal bool Observe(long window, int state, long positionMs, long elapsedMs)
        {
            if (window == 0 || state != 2 || positionMs <= 0 || elapsedMs < 0)
            {
                previousWindow = 0;
                return false;
            }
            bool moving = previousWindow == window && positionMs > previousPosition
                && elapsedMs > previousTime && elapsedMs - previousTime <= 5000;
            previousWindow = window;
            previousPosition = positionMs;
            previousTime = elapsedMs;
            return moving;
        }
    }

    private static PlaybackReading SamplePotStartup(PlaybackSession session)
    {
        try
        {
            var process = session.Process;
            int pid = session.PlayerProcessId;
            if (pid <= 0 || process == null || process.HasExited || process.Id != pid
                || process.StartTime.ToUniversalTime() != session.PlayerStartedUtc) return null;
            var sample = new PlaybackReading();
            if (!ReadPotClock(FindPotPlayerWindow(pid), pid, sample) || process.HasExited) return null;
            sample.At = PlaybackMs();
            return sample;
        }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private sealed partial class LauncherUi
    {
        private void PumpPotStartups()
        {
            long now = PlaybackMs();
            foreach (PlaybackSession session in sessions)
            {
                if (session.Player != "potplayer" || session.Ended || session.UserStopped
                    || session.HistoryRecorded || session.PotAdvanced || session.SamplingPotStartup
                    || now < session.NextPotStartup) continue;
                session.SamplingPotStartup = true;
                // Window messages have a bounded wait, but never put them in
                // the UI's fast timer. At most one worker per unconfirmed player.
                session.NextPotStartup = now + (session.PotPaused || session.PlaybackPhase == "unconfirmed" ? 1500 : 250);
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    PlaybackReading sample = SamplePotStartup(session);
                    try
                    {
                        form.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate
                        {
                            session.SamplingPotStartup = false;
                            if (session.Ended || session.UserStopped || session.HistoryRecorded
                                || !sessions.Contains(session)) return;
                            bool wasPaused = session.PotPaused;
                            session.PotPaused = sample != null && sample.Mode == "paused";
                            session.PotAdvanced = sample != null && PlaybackMs() - sample.At <= 1500
                                ? session.PotProgress.Observe(sample.Generation, session.PotPaused ? 1 : 2, sample.Position, sample.At)
                                : session.PotProgress.Observe(0, 0, 0, 0);
                            if (session.PotAdvanced || session.PotPaused != wasPaused) RefreshSessions();
                        });
                    }
                    catch (InvalidOperationException ex)
                    {
                        // The launcher can close before the worker posts.
                        if (!form.IsDisposed && !form.Disposing) Diagnostics.Report("返回播放器起播采样", ex);
                    }
                });
            }
        }
    }

    private static string PotPlaybackStatus(PlaybackSession session)
    {
        // Query the owned process only, with a bounded wait if its UI is busy.
        try
        {
            if (session.Process == null || session.Process.HasExited) return "状态不可用";
            IntPtr window = FindPotPlayerWindow(session.PlayerProcessId);
            if (window == IntPtr.Zero) return "状态不可用";
            ulong status;
            UIntPtr pos;
            if (!TryReadPotStatus(window, out status)) return "状态不可用";
            string state = status == 2 ? "播放中" : status == 1 ? "暂停" : "停止或无媒体";
            if ((status == 1 || status == 2)
                && SendMessageTimeoutW(window, 0x400, (UIntPtr)0x5004, IntPtr.Zero, 2, 25, out pos) != IntPtr.Zero
                && pos.ToUInt64() <= int.MaxValue)
                state += " · 播放位置 " + (pos.ToUInt64() / 1000.0).ToString("0.0", MetricCulture) + " s";
            return state;
        }
        catch (InvalidOperationException) { return "状态不可用"; }
        catch (System.ComponentModel.Win32Exception) { return "状态不可用"; }
    }

    private static string[] ReadMetricSlot(string path, int pid, long now, out long timestamp)
    {
        timestamp = 0;
        if (!File.Exists(path)) return null;
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] data = new byte[256];
                int length = file.Read(data, 0, data.Length);
                if (length == 0 || length == data.Length || data[length-1] != 10) return null;
                string[] fields = Encoding.ASCII.GetString(data, 0, length-1).TrimEnd('\r').Split(' ');
                int sourcePid;
                if (!((fields.Length == 7 && fields[0] == "v1") || (fields.Length == 8 && fields[0] == "v2")
                    || (fields.Length == 11 && fields[0] == "v3")) || !int.TryParse(fields[2], NumberStyles.None, MetricCulture, out sourcePid)
                    || sourcePid != pid || !long.TryParse(fields[1], NumberStyles.None, MetricCulture, out timestamp)
                    || timestamp > now || timestamp < now - 4) return null;
                return fields;
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string MetricNumber(string value, bool signed)
    {
        double number;
        if (!double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, MetricCulture, out number)
            || double.IsNaN(number) || double.IsInfinity(number) || (!signed && number < 0) || Math.Abs(number) > 1e10) return "—";
        return number.ToString(signed ? "+0.00;-0.00;0.00" : "0.00", MetricCulture);
    }

    private static string MetricCount(string value)
    {
        long count;
        return long.TryParse(value, NumberStyles.None, MetricCulture, out count) ? count.ToString(MetricCulture) : "—";
    }

    private static string[] LatestMpvSlot(string statePath, int pid, long now, out long stamp)
    {
        long recent, prior;
        string first = statePath + ".metrics";
        var a = ReadMetricSlot(first + "0", pid, now, out recent);
        var b = ReadMetricSlot(first + "1", pid, now, out prior);
        var fields = a != null && (b == null || recent >= prior) ? a : b;
        stamp = ReferenceEquals(fields, a) ? recent : prior;
        return fields;
    }

    private static bool ReadMpvClock(PlaybackReading result, string statePath, int pid, long now)
    {
        return ReadMpvClockSample(result, statePath, pid, now, false);
    }

    private static bool ReadMpvClockSample(PlaybackReading result, string statePath, int pid, long now, bool requirePlaying)
    {
        long stamp, position = -1, generation;
        var fields = LatestMpvSlot(statePath, pid, now, out stamp);
        if (fields == null || fields[0] != "v3" || (fields[7] != "playing" && (requirePlaying || fields[7] != "waiting"))
            || !long.TryParse(fields[10], NumberStyles.None, MetricCulture, out generation) || generation <= 0
            || (fields[8] != "-" && (!long.TryParse(fields[8], NumberStyles.None, MetricCulture, out position)
                || position > 100000000000L))) return false;
        switch (fields[9])
        {
            case "running": case "paused": case "seeking": case "retrying":
            case "detached": case "idle": case "buffering": break;
            default: return false;
        }
        if (fields[6] != "-")
        {
            double seconds;
            if (!double.TryParse(fields[6], NumberStyles.AllowDecimalPoint, MetricCulture, out seconds)
                || !(seconds >= 0 && seconds <= 1e7)) return false;
            result.Cache = (long)Math.Round(seconds * 1000);
        }
        result.Mode = fields[9];
        result.Generation = generation;
        result.Stamp = stamp;
        result.Position = position;
        return true;
    }

    internal static string ReadMpvMetrics(string statePath, int pid, long now)
    {
        long stamp;
        var fields = LatestMpvSlot(statePath, pid, now, out stamp);
        if (fields == null) return "mpv 暂无新采样";
        if (fields[0] == "v3" && fields[9] == "detached") return "mpv 已切换媒体";
        string time = DateTimeOffset.FromUnixTimeSeconds(stamp).LocalDateTime.ToString("HH:mm:ss", MetricCulture);
        return "A-V " + MetricNumber(fields[3], true) + " ms  ·  丢帧 解码 " + MetricCount(fields[4])
            + " / 输出 " + MetricCount(fields[5]) + "  ·  缓存 " + MetricNumber(fields[6], false) + " s  ·  采样 " + time;
    }

    internal static string ReadPlaybackPhase(string statePath, int pid, out bool played, out int quality)
    {
        played = false;
        quality = 0;
        string phase = null;
        long latest = 0;
        for (int slot = 0; slot < 2; slot++)
        {
            try
            {
                string path = statePath + ".playback" + slot;
                if (!File.Exists(path)) continue;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] bytes = new byte[128];
                    int length = file.Read(bytes, 0, bytes.Length);
                    if (length == 0 || length == bytes.Length || bytes[length - 1] != 10) continue;
                    string[] fields = Encoding.ASCII.GetString(bytes, 0, length - 1).Split(' ');
                    int source;
                    long sequence;
                    int actual;
                    if (fields.Length != 6 || fields[0] != "v2"
                        || !int.TryParse(fields[5], NumberStyles.None, MetricCulture, out actual)
                        || !int.TryParse(fields[1], NumberStyles.None, MetricCulture, out source) || source != pid
                        || !long.TryParse(fields[2], NumberStyles.None, MetricCulture, out sequence) || sequence <= latest
                        || (fields[4] != "0" && fields[4] != "1")) continue;
                    if (fields[3] != "waiting" && fields[3] != "loading" && fields[3] != "playing"
                        && fields[3] != "retrying" && fields[3] != "ended" && fields[3] != "detached") continue;
                    latest = sequence;
                    phase = fields[3];
                    played = fields[4] == "1";
                    quality = actual;
                }
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException ex) { Diagnostics.Report("读取播放器状态", ex); }
        }
        // mpv writes the phase and metrics separately. If the phase slot is
        // locked, its last complete value may still say "playing" while the
        // user has already replaced the stream. Detachment is terminal.
        if (phase != "detached" && pid > 0 && !string.IsNullOrEmpty(statePath))
        {
            long stamp, generation;
            string[] sample = LatestMpvSlot(statePath, pid, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out stamp);
            if (sample != null && sample[0] == "v3" && sample[7] == "waiting"
                && sample[8] == "-" && sample[9] == "detached"
                && long.TryParse(sample[10], NumberStyles.None, MetricCulture, out generation) && generation > 0)
                return "detached";
        }
        return phase;
    }

    private static bool MpvDetached(string statePath, int pid)
    {
        if (pid <= 0 || string.IsNullOrEmpty(statePath)) return false;
        bool played;
        int quality;
        return ReadPlaybackPhase(statePath, pid, out played, out quality) == "detached";
    }

    private static string CachedPotPlaybackStatus(PlaybackSession session, bool fresh)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (fresh || session.PotStatus == null || now - session.PotStatusAt >= System.Diagnostics.Stopwatch.Frequency)
        {
            session.PotStatus = PotPlaybackStatus(session);
            session.PotStatusAt = now;
        }
        return session.PotStatus;
    }

    private static string PlayerMetricsSummary(PlaybackSession session, bool fresh = false)
    {
        if (session.Ended) return "会话已结束";
        if (session.Player == "potplayer")
            return "PotPlayer " + CachedPotPlaybackStatus(session, fresh) + "  ·  " + PotUnavailable;
        if (session.PlayerProcessId <= 0 || session.Target == null || string.IsNullOrEmpty(session.Target.SessionId)) return "mpv 等待首个采样";
        return ReadMpvMetrics(SessionRoomStatePath(session.Target), session.PlayerProcessId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
}
