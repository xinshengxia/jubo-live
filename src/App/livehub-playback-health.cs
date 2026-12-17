using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

internal static partial class LiveHub
{
    // Session policy adapted from Jubo Live Rust 1.1.18. See THIRD_PARTY_NOTICES.md.
    // Missing values are distinct from real zeroes. Times and ages are milliseconds.
    internal sealed class PlaybackReading
    {
        internal long At, Active, Connection, Bytes, Video, VideoAge, SentAge;
        internal long Writing = -1, LastWrite, MaxWrite, Timeouts;
        internal long Position = -1, Duration = -1, Cache = -1, Generation, Stamp;
        internal string Mode, State;

        internal bool Disconnected
        {
            get { return State == "disconnected" || State == "timeout" || State == "write-error"; }
        }

        internal bool FlowsAfter(PlaybackReading prior)
        {
            return Active == 1 && State == "streaming" && Video > prior.Video && Bytes > prior.Bytes
                && VideoAge >= 0 && VideoAge < 2000 && SentAge >= 0 && SentAge < 2000 && Writing < 1000;
        }

        internal bool Continues(PlaybackReading prior, long elapsed)
        {
            return prior != null && elapsed > 0 && elapsed <= 5000 && At > prior.At && Connection == prior.Connection
                && Generation == prior.Generation && Video >= prior.Video && Bytes >= prior.Bytes
                && ((Stamp == 0 && prior.Stamp == 0) || (Stamp > prior.Stamp && Stamp - prior.Stamp <= 5))
                && (Position < 0 || prior.Position < 0 || Math.Abs(Position - prior.Position) <= elapsed + 5000);
        }
    }

    internal sealed class MovingWindow
    {
        private long length = -1, since;
        private int changes;
        private bool nonlinear;
        internal long Tail = -1;

        internal void Reset() { length = Tail = -1; changes = 0; nonlinear = false; }

        internal void Observe(long now, PlaybackReading old, PlaybackReading next, bool flow)
        {
            if (!flow || next.Mode != "running" || next.Duration <= 0 || next.Position < 0 ||
                next.Position > next.Duration || old.Position < 0)
            {
                Reset();
                return;
            }
            if (length < 0 || Math.Abs(length - next.Duration) > 2000)
            {
                Reset();
                length = next.Duration;
                since = now;
            }
            long delta = next.Position - old.Position;
            if (delta != 0) { changes++; nonlinear |= delta < 500; }
            if (changes >= 3 && nonlinear && now - since >= 8000) Tail = next.Duration - next.Position;
        }
    }

    // A 32-bit byte boundary is evidence for a prompt only. It is never an
    // instruction to seek, clear a user's pause or automatically reopen.
    internal sealed class PotBoundary
    {
        private int moving;
        private long crossed = -1, paused = -1;

        internal void Reset() { moving = 0; crossed = paused = -1; }

        internal bool Observe(long now, PlaybackReading old, PlaybackReading next, bool flow)
        {
            if (!flow || old.Duration <= 0 || next.Duration <= 0 || old.Position < 0 || next.Position < 0
                || Math.Abs(old.Duration - next.Duration) > 10000)
            {
                Reset();
                return false;
            }
            if ((next.Bytes >> 32) == (old.Bytes >> 32) + 1 && moving >= 2 && old.Mode == "running") crossed = now;
            if (crossed >= 0 && now - crossed > 60000) Reset();
            if (next.Mode == "running")
            {
                if (paused >= 0) Reset();
                if (old.Position != next.Position) moving++;
                return false;
            }
            moving = 0;
            if (crossed < 0 || next.Mode != "paused" || next.Position == 0 || Math.Abs(next.Duration - next.Position) > 300
                || (paused >= 0 && (old.Position != next.Position || old.Duration != next.Duration)))
            {
                Reset();
                return false;
            }
            if (paused < 0) paused = now;
            return now - paused >= 8000;
        }
    }

    // UI-independent state machine. A claim is specific to this monitor and incident.
    internal sealed class PlaybackHealth
    {
        private readonly MovingWindow window = new MovingWindow();
        private readonly PotBoundary boundary = new PotBoundary();
        private readonly Queue<PlaybackReading> history = new Queue<PlaybackReading>();
        private long observed = -1, gap = -1, suspectAt, lastPrompt = -1, recovering = -1;
        private long serial, alert;
        private string suspect;
        private bool advanced, dismissed;
        private int good;
        internal string Status = "等待有效采样";
        internal PlaybackReading Last;
        internal long RecoveryMs = -1;
        internal long Tail { get { return window.Tail; } }

        internal void Replacement(long now) { recovering = lastPrompt = now; }

        internal long Alert(long now)
        {
            return Last != null && now >= observed && now - observed <= 5000 && !dismissed ? alert : 0;
        }

        internal bool Claim(long id, long now)
        {
            if (id == 0 || Alert(now) != id) return false;
            dismissed = true;
            alert = 0;
            gap = recovering = -1;
            Status = "已忽略本次提示";
            return true;
        }

        private void ClearIncident()
        {
            alert = 0;
            dismissed = false;
            suspect = null;
        }

        internal void Reset()
        {
            ClearIncident();
            window.Reset();
            boundary.Reset();
            good = 0;
            advanced = false;
            Last = null;
            gap = -1;
            Status = "等待有效采样";
        }

        private string Trace(long now)
        {
            var text = new StringBuilder();
            foreach (var r in history)
            {
                if (now - r.At > 120000) continue;
                text.AppendFormat(CultureInfo.InvariantCulture, " -{0}s#{1}/{2}/{3}/v{4}/b{5}/p{6}/w{7}",
                    (now - r.At) / 1000, r.Connection, r.State, r.Mode, r.Video, r.Bytes, r.Position, r.Writing);
            }
            return text.ToString();
        }

        internal string Observe(bool pot, long now, PlaybackReading r)
        {
            if (r == null || now < r.At || now - r.At > 2500 || r.Active > 1 ||
                (r.Active == 0) != r.Disconnected || r.State == "waiting" || r.State == "ended"
                || r.Mode == "seeking" || r.Mode == "retrying" || r.Mode == "detached"
                || (!pot && r.Mode == "paused") || (pot && r.Position < 0))
            {
                Reset();
                if (r != null) Status = r.Mode == "paused" ? "已暂停" : r.Mode == "seeking" ? "正在定位"
                    : r.Mode == "detached" ? "已切换媒体" : r.Mode == "retrying" ? "播放器正在重试" : "等待媒体";
                return null;
            }
            while (history.Count >= 60 || (history.Count > 0 && now - history.Peek().At > 120000)) history.Dequeue();
            history.Enqueue(r);
            var old = Last;
            long elapsed = now - observed;
            observed = now;
            if (!r.Continues(old, elapsed)
                || (pot && old.Mode == "paused" && r.Mode == "paused" && r.Position != old.Position))
            {
                Reset();
                Last = r;
                Status = "正在核对进度";
                return null;
            }
            Last = r;
            bool flow = r.FlowsAfter(old);
            bool positions = old.Position >= 0 && r.Position >= 0;
            bool changed = positions && r.Position != old.Position;
            if (pot) window.Observe(now, old, r, flow);
            bool atBoundary = pot && boundary.Observe(now, old, r, flow);
            if (flow && r.Mode == "running" && changed && (r.Position > old.Position || Tail >= 0))
            {
                advanced = true;
                good++;
                if (recovering < 0 && suspect != null) recovering = suspectAt;
                ClearIncident();
                Status = Tail >= 0 ? "滚动时移中" : "播放进度正常";
                if (good < 2)
                {
                    if (recovering >= 0 || gap >= 0) Status = "正在确认恢复";
                    return null;
                }
                long since = recovering >= 0 ? recovering : gap;
                gap = recovering = -1;
                if (since < 0) return null;
                RecoveryMs = now - since;
                return "progress confirmed twice recovery_ms=" + RecoveryMs + " connection=" + r.Connection;
            }

            good = 0;
            bool upstreamGap = r.VideoAge >= 4000 && r.Writing < 0;
            if (advanced && upstreamGap && old.Mode != "paused" && r.Mode != "paused" && gap < 0) gap = now;
            bool afterGap = gap >= 0 && (now - gap <= 120000 || suspect != null);
            string issue = null;
            if (advanced && atBoundary) issue = "PotPlayer 在大流量边界停在时移窗口尾部";
            else if (advanced && flow && pot && afterGap && !changed && r.Mode == "paused" && old.Mode == "paused")
                issue = "直播已恢复，PotPlayer 仍暂停";
            else if (advanced && !pot && r.Disconnected && !changed && (r.Position < 0 || r.Cache == 0))
                issue = "播放器连接已断开，播放进度未恢复";
            else if (advanced && flow && !changed && (r.Mode == "running" || r.Mode == "buffering" || r.Mode == "idle")
                && (pot ? afterGap : r.Cache == 0 || r.Position < 0 || r.Mode == "buffering" || (r.Cache >= 0 && old.Cache == r.Cache)))
                issue = "仍在送流，播放进度持续未更新";

            if (issue == null)
            {
                ClearIncident();
                Status = r.Writing >= 1000 ? "等待播放器读取" : upstreamGap ? "等待上游视频"
                    : r.Mode == "paused" ? "已暂停" : r.Mode == "buffering" ? "缓冲中" : "观察播放进度";
                return null;
            }
            if (issue != suspect)
            {
                ClearIncident();
                suspect = issue;
                suspectAt = now;
            }
            Status = "正在确认播放进度";
            if (now - suspectAt < 20000) return null;
            Status = dismissed ? "已忽略本次提示" : suspect;
            if (alert != 0 || dismissed || (lastPrompt >= 0 && now - lastPrompt < 60000)) return null;
            lastPrompt = now;
            alert = ++serial;
            if (recovering < 0) recovering = gap >= 0 ? gap : suspectAt;
            return "issue=" + issue + " reason=" + r.State + " max_write_ms=" + r.MaxWrite
                + " timeouts=" + r.Timeouts + Trace(now);
        }
    }
}
