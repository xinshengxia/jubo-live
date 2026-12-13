using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class LiveHub
{
    /// Continuous output time with one shared offset and a cross-track epoch
    /// guard. Only four timestamp bytes are changed; encoded payload/CTS stays.
    ///
    /// 与 Rust src/flv.rs 的 ClockEpoch 等价：一次时钟代际切换只改一次共享偏移；
    /// 两轨都确认新代际之前，另一轨的旧尾部按原始时间戳窗口识别并丢弃，
    /// 避免旧音频套上新偏移后冒充「已追上」，把音画相对时间改坏。
    private sealed class RelayTimeline
    {
        private const long JumpLimit = 2000;
        private readonly long[] last = { -1, -1 };
        private readonly long[] rawLast = { -1, -1 };
        private readonly bool[] catching = { false, false };
        private long shift;
        private bool epoch;
        private long epochOrigin, epochLatest;
        private long epochStarted;
        private static readonly long EpochGuardTicks = Stopwatch.Frequency * 5;
        private readonly bool[] confirmed = { false, false };
        private bool epochTailDropping;
        public bool Exhausted;
        public long Jumps;                 // 非传输层归零的跳变修正次数（与 Rust jumps 同义）
        public long Corrections;           // 所有代际切换次数，含重连归零
        public long LastJumpMs;            // 最近一次修正的原始跳变幅度（毫秒）
        public string LastReason;          // 最近一次修正的原因分类（只进日志，不含 URL）
        public long DiscardedEpochTail;    // 丢弃的旧代际尾包数
        public long EpochTailEpisodes;     // 发生过旧代际尾包丢弃的代际次数

        public void BeginReconnect()
        {
            catching[0] = last[0] >= 0; catching[1] = last[1] >= 0;
            // 未完成的代际保护跨 HTTP 边界保留：旧尾巴不能因为换了连接就套上新偏移。
        }
        private void BeginEpoch(int slot, long raw, long target, bool transportReset, long jumpMs, string reason)
        {
            // 用原始时钟算偏移，绝不从 clamp 后的中间值反推。
            shift = target - raw;
            epoch = true; epochOrigin = epochLatest = raw; epochTailDropping = false;
            epochStarted = Stopwatch.GetTimestamp();
            confirmed[0] = last[0] < 0; confirmed[1] = last[1] < 0;
            confirmed[slot] = true; catching[slot] = false;
            Corrections++; LastJumpMs = jumpMs; LastReason = reason;
            if (!transportReset) Jumps++;
        }
        public bool Accept(byte[] tag)
        {
            long boundary = Math.Max(0, Math.Max(last[0], last[1]));
            if (FlvTagIsCodecHeader(tag)) { SetFlvTagTimestamp(tag, boundary); return true; }
            int slot = tag[0] == 8 ? 0 : (tag[0] == 9 ? 1 : -1);
            if (slot < 0) return true;
            long raw = (long)(uint)FlvTagTimestamp(tag);
            // A missing track must not keep the old-generation filter alive forever.
            // After the same five-second guard as Rust, ordinary jump detection can
            // rebase a new response instead of discarding its every media tag.
            if (epoch && Stopwatch.GetTimestamp() - epochStarted >= EpochGuardTicks)
                epoch = false;
            if (epoch)
            {
                // 允许另一轨首包略早于本轨（正常交错），但拒绝旧代际数秒外的尾部；
                // 上沿随已确认的最新原始时间戳前移，暂时缺席的轨之后仍能加入新时钟。
                long lower = Math.Max(0, epochOrigin - JumpLimit), upper = epochLatest + JumpLimit;
                if (raw < lower || raw > upper)
                {
                    if (!epochTailDropping) { epochTailDropping = true; EpochTailEpisodes++; }
                    DiscardedEpochTail++; return false;
                }
                confirmed[slot] = true; epochLatest = Math.Max(epochLatest, raw);
            }
            long adjusted = raw + shift;
            bool wasCatching = catching[slot];
            if (!epoch && last[slot] >= 0)
            {
                long forward = adjusted - boundary, backward = last[slot] - adjusted;
                bool clockReset = wasCatching && raw < 1000 && rawLast[slot] - raw > JumpLimit;
                if (clockReset || forward > JumpLimit || (!wasCatching && backward > JumpLimit))
                {
                    string reason = clockReset ? "时钟归零" : forward > JumpLimit ? "前向跳变" : "后向跳变";
                    long jumpMs = forward > JumpLimit ? forward : -backward;
                    BeginEpoch(slot, raw, boundary + (clockReset ? 1 : 20), clockReset, jumpMs, reason);
                    adjusted = raw + shift;
                }
            }
            if (wasCatching && !epoch)
            {
                if (adjusted <= last[slot]) return false;
                catching[slot] = false;
            }
            else if (epoch)
            {
                // 已转发的轨不能因旧代际尾包而倒退，即使它落在代际交错窗口内。
                if (adjusted < last[slot] || (wasCatching && adjusted == last[slot])) return false;
                catching[slot] = false;
            }
            if (adjusted < 0 || adjusted > uint.MaxValue) { Exhausted = true; return false; }
            last[slot] = Math.Max(last[slot], adjusted); rawLast[slot] = raw;
            SetFlvTagTimestamp(tag, adjusted);
            if (epoch && confirmed[0] && confirmed[1]) epoch = false;
            return true;
        }
    }

    // Header bytes and HTTP 200 are not evidence that playback recovered.
    // 与 Rust relay.rs 的 MediaProgress 对齐：需要足够 tag 数、足够音视频字节，
    // 且至少一条轨的时间戳真实推进 ≥1s；FLV 头、初始化包和静止时间戳都不算恢复。
    private sealed class RelayMediaProgress
    {
        private long count, bytes;
        private readonly long[] first = { -1, -1 };
        private readonly long[] last = { -1, -1 };
        public bool Stable;
        public bool Observe(byte[] tag)
        {
            if (Stable || tag == null || tag.Length < 11) return false;
            if (tag[0] != 8 && tag[0] != 9) return false;
            int payload = (tag[1] << 16) | (tag[2] << 8) | tag[3];
            if (payload <= 0 || FlvTagIsCodecHeader(tag)) return false;
            long timestamp = (long)(uint)FlvTagTimestamp(tag);
            int slot = tag[0] == 8 ? 0 : 1;
            if (first[slot] < 0) first[slot] = timestamp;
            last[slot] = Math.Max(last[slot], timestamp); count++; bytes += tag.Length;
            // Cross-track offset is not playback progress: at least one track's
            // own timestamps must advance, even when audio and video start apart.
            bool advanced = (first[0] >= 0 && last[0] - first[0] >= 1000)
                || (first[1] >= 0 && last[1] - first[1] >= 1000);
            Stable = count >= 24 && bytes >= 8192 && advanced;
            return Stable;
        }
    }

    /// 连续无有效媒体进展预算（与 Rust relay.rs 的 consecutive_failures 同义）：
    /// 有效音视频转发会 Recover()，只有「连上却拿不到可播放音视频」才累计失败。
    internal sealed class RelayProgressBudget
    {
        internal const int Limit = 500;
        private int failures;
        internal int ConsecutiveFailures { get { return failures; } }
        internal bool Exhausted { get { return failures >= Limit; } }
        internal void Recover() { failures = 0; }
        internal void FailedAttempt() { if (failures < Limit) failures++; }
    }

}
