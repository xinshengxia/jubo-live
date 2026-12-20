// Adapted from Jubo Live Rust 1.1.20, relay/keyframe.rs (GPL-3.0).
// See THIRD_PARTY_NOTICES.md. Fail closed on unfamiliar codec parameters.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

internal static partial class LiveHub
{
    private static Stream StartNearLive(Stream source)
    {
        var prefix = new byte[2 * 1024 * 1024];
        int used = 0;
        var timer = Stopwatch.StartNew();
        IAsyncResult pending = null;
        while (used < prefix.Length && timer.ElapsedMilliseconds < 150)
        {
            pending = source.BeginRead(prefix, used, Math.Min(65536, prefix.Length - used), null, null);
            if (!pending.IsCompleted && !pending.AsyncWaitHandle.WaitOne(Math.Max(0, 150 - (int)timer.ElapsedMilliseconds)))
                break;
            int read = source.EndRead(pending);
            pending = null;
            if (read <= 0) break;
            used += read;
        }
        int original = used;
        used = TrimLivePrefix(prefix, used);
        if (used != original) RelayLog("从较新关键帧起播，略过字节=" + (original - used));
        // Finish any in-flight read only once the player consumes the prefix.
        var input = new PrefixedStream(prefix, 0, used, source);
        if (pending != null) input.ContinueRead(pending, original);
        return input;
    }

    private sealed class StartupFrame
    {
        internal int Offset, Length, Track;
        internal long Time, Key = -1;
    }

    private static bool Nal(byte[] data, ref int at, int width, int end, out int type)
    {
        type = 0;
        if (at + width > end) return false;
        long size = 0;
        for (int n = 0; n < width; n++) size = size * 256 + data[at++];
        if (size < 2 || size > end - at || data[at] >= 128) return false;
        type = data[at] & 31;
        at += (int)size;
        return true;
    }

    private static int AvcWidth(byte[] tag)
    {
        if (tag.Length < 29 || tag[11] != 0x17 || tag[12] != 0 || tag[13] + tag[14] + tag[15] != 0
            || tag[16] != 1 || (tag[21] & 31) != 1) return 0;
        int width = 1 + (tag[20] & 3), at = 22, end = tag.Length - 4, type;
        if (width == 3 || !Nal(tag, ref at, 2, end, out type) || type != 7 || at < 28
            || at >= end || tag[at++] != 1 || !Nal(tag, ref at, 2, end, out type) || type != 8) return 0;
        return width;
    }

    private static bool ValidPicture(byte[] tag, int width)
    {
        bool frame = false;
        int at = 16, count = 0, type;
        while (at < tag.Length - 4)
        {
            if (++count > 256 || !Nal(tag, ref at, width, tag.Length - 4, out type)) return false;
            if (type == 1 || type == 5)
            {
                if ((type == 5) != (tag[11] == 0x17)) return false;
                frame = true;
            }
            else if (type != 6 && type != 9 && type != 12) return false;
        }
        return frame;
    }

    private static int TrimLivePrefix(byte[] data, int length)
    {
        if (length < 13 || data[0] != 70 || data[1] != 76 || data[2] != 86 || data[3] != 1
            || data[4] != 5 || data[8] != 9 || data[5] + data[6] + data[7] + data[9] + data[10]
            + data[11] + data[12] != 0) return length;
        int at = 13, width = 0;
        bool aac = false;
        long[] last = { -1, -1 };
        long origin = -1, latest = -1;
        var frames = new List<StartupFrame>();
        using (var stream = new MemoryStream(data, 0, length, false))
        {
            stream.Position = at;
            while (length - at >= 11)
            {
                int size = 15 + (data[at + 1] << 16) + (data[at + 2] << 8) + data[at + 3];
                if (size > length - at) break;
                if (frames.Count >= 2048) return length;
                var tag = ReadCompleteFlvTag(stream, null);
                if (tag == null || tag[8] + tag[9] + tag[10] != 0) return length;
                long ts = (uint)FlvTagTimestamp(tag);
                var item = new StartupFrame { Offset = at, Length = size, Track = -1, Time = ts };
                if (tag[0] == 18)
                {
                    if (last[0] >= 0 || last[1] >= 0) return length;
                }
                else if (FlvTagIsCodecHeader(tag))
                {
                    if (tag[0] == 9)
                    {
                        if (width != 0 || (width = AvcWidth(tag)) == 0) return length;
                    }
                    else
                    {
                        if (aac || size < 19 || tag[13] >> 3 != 2 || ((tag[13] & 7) * 2 + (tag[14] >> 7)) >= 13
                            || ((tag[14] >> 3) & 15) < 1 || ((tag[14] >> 3) & 15) > 7) return length;
                        aac = true;
                    }
                }
                else if (tag[0] == 8)
                {
                    if (!aac || size <= 17 || tag[11] >> 4 != 10 || tag[12] != 1) return length;
                    item.Track = 0;
                }
                else
                {
                    long pts = VideoPts(tag);
                    if (width == 0 || pts < 0 || !ValidPicture(tag, width)) return length;
                    if (tag[11] == 0x17)
                    {
                        if (Math.Abs(ts - pts) > 250) return length;
                        if (origin < 0) origin = pts;
                        item.Key = pts;
                    }
                    else if (origin < 0) return length;
                    latest = Math.Max(latest, pts);
                    item.Track = 1;
                }
                if (item.Track >= 0)
                {
                    long prev = last[item.Track];
                    if (prev >= 0 && (ts < prev || ts - prev > 500)) return length;
                    last[item.Track] = ts;
                    if (Math.Min(last[0], last[1]) >= 0 && Math.Abs(last[0] - last[1]) > 500) return length;
                }
                frames.Add(item);
                at += size;
            }
        }
        var cut = frames.FindLast(f => f.Key >= origin + 1500 && f.Key <= origin + 4000
            && Math.Min(last[0], latest) >= f.Key + 1500);
        if (cut == null || !frames.Exists(f => f.Track == 0 && f.Time >= cut.Key && f.Time <= cut.Key + 100))
            return length;
        int dest = 13;
        foreach (var f in frames)
        {
            if ((f.Track == 1 && f.Offset < cut.Offset) || (f.Track == 0 && f.Time < cut.Key)) continue;
            Buffer.BlockCopy(data, f.Offset, data, dest, f.Length);
            dest += f.Length;
        }
        Buffer.BlockCopy(data, at, data, dest, length - at);
        return dest + length - at;
    }
}
