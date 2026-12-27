using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class LiveHub
{
    // Keep the local combination separate from exports. Never serialize Target:
    // it can contain a temporary upstream address or an audio device ID.
    private static string MultiPath
    {
        get { return string.IsNullOrEmpty(Favorites) ? null : Favorites + ".multi.json"; }
    }

    private sealed class MultiRoom
    {
        public string room { get; set; }
        public string quality { get; set; }
        public string player { get; set; }

        internal Target Target()
        {
            Target target = room == null || room.Length > 160 ? null : Parse(room, "bili");
            if (target == null || target.Platform + ":" + target.Room != room ||
                (quality != "best" && quality != "high" && quality != "low") ||
                (player != "mpv" && player != "potplayer"))
                throw new InvalidDataException("多看组合中的房间或播放参数无效。");
            target.Quality = quality == "low" ? "smooth" : quality;
            return target;
        }
    }

    private sealed class MultiGroup
    {
        public int version { get; set; }
        public int layout { get; set; }
        public List<MultiRoom> rooms { get; set; }
    }

    private static MultiGroup ParseMultiGroup(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 8192)
            throw new InvalidDataException("多看组合大小无效。");
        var data = new JavaScriptSerializer { MaxJsonLength = 8192, RecursionLimit = 8 }
            .DeserializeObject(text) as Dictionary<string, object>;
        object version, layout, entries;
        if (data == null || data.Count != 3 || !data.TryGetValue("version", out version) || !object.Equals(version, 1)
            || !data.TryGetValue("layout", out layout) || !(layout is int)
            || ((int)layout != 0 && (int)layout != 2 && (int)layout != 4)
            || !data.TryGetValue("rooms", out entries) || !(entries is object[]))
            throw new InvalidDataException("多看组合格式无效。");
        var group = new MultiGroup { version = 1, layout = (int)layout, rooms = new List<MultiRoom>() };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rooms = (object[])entries;
        if (rooms.Length < 2 || rooms.Length > 4) throw new InvalidDataException("多看组合房间数无效。");
        foreach (object value in rooms)
        {
            var row = value as Dictionary<string, object>;
            object room, quality, player;
            if (row == null || row.Count != 3 || !row.TryGetValue("room", out room)
                || !row.TryGetValue("quality", out quality) || !row.TryGetValue("player", out player)
                || !seen.Add(room as string)) throw new InvalidDataException("多看组合含无效或重复房间。");
            var item = new MultiRoom { room = room as string, quality = quality as string, player = player as string };
            item.Target();
            group.rooms.Add(item);
        }
        return group;
    }

    private static MultiGroup ReadMultiGroup(string file)
    {
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("多看组合文件不能是链接。");
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            if (stream.Length <= 0 || stream.Length > 8192) throw new InvalidDataException();
            byte[] bytes = new byte[(int)stream.Length];
            if (!ReadExactly(stream, bytes, bytes.Length)) throw new InvalidDataException();
            return ParseMultiGroup(new UTF8Encoding(false, true).GetString(bytes));
        }
    }

    private static void SaveMultiGroup(MultiGroup group)
    {
        string path = MultiPath;
        if (path == null) throw new IOException();
        string text = new JavaScriptSerializer().Serialize(group);
        ParseMultiGroup(text);
        WithDataLock(path, delegate {
            if (File.Exists(path)) ReadMultiGroup(path); // Leave damaged or foreign files intact.
            AtomicWriteAllText(path, text);
        }, 100);
    }

    private static bool MultiOwned(PlaybackSession session)
    {
        if (session == null || !session.HistoryRecorded || session.Ended || session.UserStopped ||
            session.Target == null || string.IsNullOrEmpty(session.Target.SessionId) ||
            session.Process == null || session.PlayerProcessId <= 0 ||
            session.PlayerStartedUtc == DateTime.MinValue || string.IsNullOrEmpty(session.PlayerExecutable)) return false;
        try
        {
            Process process = session.Process;
            return !process.HasExited && process.Id == session.PlayerProcessId
                && process.StartTime.ToUniversalTime() == session.PlayerStartedUtc
                && string.Equals(PlayerProcessImagePath(process), session.PlayerExecutable, StringComparison.OrdinalIgnoreCase)
                && !PlaybackDetached(session, true);
        }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }
    }

    // A real mpv activity sample is required even for direct, non-relayed playback.
    private static long MultiGeneration(PlaybackSession session)
    {
        if (!MultiOwned(session) || session.Player != "mpv" || session.PlaybackPhase != "playing") return 0;
        return ActiveMultiGeneration(SessionRoomStatePath(session.Target), session.PlayerProcessId);
    }

    private static long ActiveMultiGeneration(string path, int pid)
    {
        // A new file can be loading before its detach notice arrives. Both
        // live slots must still confirm actual media, not a cached UI label.
        var sample = new PlaybackReading();
        if (!ReadMpvClockSample(sample, path, pid, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), true)) return 0;
        if (sample.Mode != "running" && sample.Mode != "paused" && sample.Mode != "buffering") return 0;
        bool played;
        int quality;
        return ReadPlaybackPhase(path, pid, out played, out quality) == "playing" && played ? sample.Generation : 0;
    }

    private static int MultiSlot(string action)
    {
        switch (action)
        {
            case "normal": case "quiet": case "economy": return 1;
            case "pause": case "resume": return 2;
            case "close": return 3;
            default: throw new ArgumentException("不支持此多看操作。");
        }
    }

    private static bool MultiRequest(PlaybackSession session, string action)
    {
        long generation = MultiGeneration(session);
        if (generation <= 0) return false;
        string path = SessionRoomStatePath(session.Target) + ".multi" + MultiSlot(action);
        string request = string.Format(MetricCulture, "v1 {0} {1} {2} {3} {4}\n",
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), session.PlayerProcessId, generation,
            action, Guid.NewGuid().ToString("N"));
        try { AtomicWriteAllText(path, request); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Work-area coordinates may be negative. Use adjacent integer boundaries,
    // also on odd-sized or portrait monitors, without crossing the taskbar.
    private static Rectangle MultiCell(Rectangle area, int layout, int index)
    {
        if ((layout != 2 && layout != 4) || index < 0 || index >= layout) return Rectangle.Empty;
        int columns = layout == 2 && area.Height > area.Width ? 1 : 2;
        int rows = layout / columns, x = index % columns, y = index / columns;
        if (area.Width / columns < 240 || area.Height / rows < 160) return Rectangle.Empty;
        return Rectangle.FromLTRB(area.X + area.Width * x / columns, area.Y + area.Height * y / rows,
            area.X + area.Width * (x + 1) / columns, area.Y + area.Height * (y + 1) / rows);
    }

    private static class MultiWindows
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Bounds { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Bounds rect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int size);

        private static bool Eligible(IntPtr window, int pid)
        {
            uint owner;
            var name = new StringBuilder(64);
            Bounds rect;
            int cloaked;
            if (window == IntPtr.Zero || PotWindowOwner(window, out owner) == 0 || owner != (uint)pid
                || !IsWindowVisible(window) || IsIconic(window) || IsZoomed(window)
                || GetClassNameW(window, name, name.Capacity) == 0 || name.ToString() != "mpv"
                || !GetWindowRect(window, out rect) ||
                (DwmGetWindowAttribute(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0)) return false;
            Rectangle monitor = Screen.FromHandle(window).Bounds;
            return rect.Left > monitor.Left || rect.Top > monitor.Top ||
                rect.Right < monitor.Right || rect.Bottom < monitor.Bottom;
        }

        private static IntPtr Find(int pid)
        {
            IntPtr result = IntPtr.Zero;
            EnumPotWindows(delegate(IntPtr window, IntPtr context) {
                if (!Eligible(window, pid)) return true;
                result = window;
                return false;
            }, IntPtr.Zero);
            return result;
        }

        internal static int Arrange(List<PlaybackSession> sessions, int layout)
        {
            var windows = new List<IntPtr>();
            var owners = new List<PlaybackSession>();
            var generations = new List<long>();
            foreach (PlaybackSession row in sessions)
            {
                long generation = MultiGeneration(row);
                if (generation <= 0) continue;
                IntPtr window = Find(row.PlayerProcessId);
                if (window == IntPtr.Zero || windows.Contains(window)) continue;
                windows.Add(window);
                owners.Add(row);
                generations.Add(generation);
                if (windows.Count == layout) break;
            }
            if (windows.Count < 2) return 0;
            var area = Screen.FromHandle(windows[0]).WorkingArea;
            int count = 0;
            for (int i = 0; i < windows.Count; i++)
            {
                Rectangle cell = MultiCell(area, layout, i);
                // Recheck the same owner at the point of use. Never activate,
                // un-minimize or change the stacking order of another window.
                const uint flags = 0x0004 | 0x0010 | 0x0200 | 0x4000;
                if (!cell.IsEmpty && MultiGeneration(owners[i]) == generations[i] && Eligible(windows[i], owners[i].PlayerProcessId)
                    && SetWindowPos(windows[i], IntPtr.Zero, cell.X, cell.Y, cell.Width, cell.Height, flags)) count++;
            }
            return count;
        }
    }
}
