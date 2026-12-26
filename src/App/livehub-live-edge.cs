// Live edge control for owned relay sessions. See THIRD_PARTY_NOTICES.md.
using System;
using System.IO;
using System.Text;

internal static partial class LiveHub
{
    private static int BufferIndex(Target target)
    {
        return target.BufferMode == "follow" ? 2 : target.BufferMode == "low" ? 1 : 0;
    }

    private static string BufferCaption(Target target)
    {
        return target.BufferMode == "follow" ? "跟紧直播" : target.BufferMode == "low" ? "延迟更低" : "播放更稳定";
    }

    private static string LiveEdgeOptions(Target target)
    {
        return ",live_resync_edge=" + (target.BufferMode == "follow" ? "follow" : "manual");
    }

    private static bool CanJumpLive(PlaybackSession session)
    {
        return session != null && !session.Ended && session.Player == "mpv" && !PlaybackDetached(session) && session.Target != null
            && session.Target.Relayed && !string.IsNullOrEmpty(session.Target.SessionId);
    }

    private static string RequestLiveJump(PlaybackSession session)
    {
        if (PlaybackDetached(session, true)) return "mpv 已切换媒体，无法追到原直播。";
        if (!CanJumpLive(session)) return "请选择正在播放的 mpv 中转直播。";
        var current = ReadHealthSample(session);
        if (current == null || current.Generation <= 0 || current.Mode != "running")
            return "请等播放稳定或恢复播放后重试。";
        try
        {
            AtomicWriteAllText(SessionRoomStatePath(session.Target) + ".jump",
                string.Format(MetricCulture, "v1 {0} {1} {2}\n", DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    session.PlayerProcessId, current.Generation));
            return "已请求追到直播，快进结果会显示在 mpv 窗口。";
        }
        catch (IOException) { return "暂时无法发送快进请求。"; }
        catch (UnauthorizedAccessException) { return "无法写入会话目录。"; }
    }

    private static string LiveLag(PlaybackSession session, long generation)
    {
        try
        {
            string path = SessionRoomStatePath(session.Target) + ".lag";
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (input.Length > 128) return "—";
                var bytes = new byte[(int)input.Length];
                if (ReadExactly(input, bytes, bytes.Length))
                    return ParseLag(Encoding.ASCII.GetString(bytes), DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        session.PlayerProcessId, generation);
            }
        }
        catch (IOException) { return "—"; }
        catch (UnauthorizedAccessException) { return "—"; }
        return "—";
    }

    private static string ParseLag(string line, long now, int pid, long generation)
    {
        string[] fields = line.TrimEnd('\n').Split(' ');
        long at, ms;
        if (line.EndsWith("\n", StringComparison.Ordinal) && fields.Length == 5 && fields[0] == "v1"
            && long.TryParse(fields[1], out at) && at <= now && at >= now - 3
            && fields[2] == pid.ToString(MetricCulture) && fields[3] == generation.ToString(MetricCulture)
            && long.TryParse(fields[4], out ms) && ms >= 0 && ms <= 120000)
            return (ms / 1000.0).ToString("0.0", MetricCulture) + " 秒";
        return "—";
    }

    private sealed class VideoEdge
    {
        private long next;
        internal void Record(byte[] tag, long connection, int reconnects, long corrections, RelayOutputOwnership ownership)
        {
            if (RelaySessionId == null || PlaybackMs() < next) return;
            long pts = VideoPts(tag);
            if (pts < 0) return;
            next = PlaybackMs() + 500;
            ownership.WriteIfCurrent(connection, delegate
            {
                try
                {
                    File.WriteAllText(Path.Combine(RuntimeDir, "session-" + RelaySessionId + ".state.txt.edge"),
                        string.Format(MetricCulture, "v1 {0} {1} {2} {3} {4}\n",
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), connection, reconnects, corrections, pts),
                        new UTF8Encoding(false));
                }
                catch (IOException) { return; }
                catch (UnauthorizedAccessException) { return; }
            });
        }
    }

    private static long VideoPts(byte[] tag)
    {
        if (tag.Length <= 20 || tag[0] != 9 || (tag[11] != 0x17 && tag[11] != 0x27) || tag[12] != 1) return -1;
        int offset = (sbyte)tag[13] * 65536 + tag[14] * 256 + tag[15];
        return Math.Abs(offset) > 1000 ? -1 : (long)(uint)FlvTagTimestamp(tag) + offset;
    }
}
