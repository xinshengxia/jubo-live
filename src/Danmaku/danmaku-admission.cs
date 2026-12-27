using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

internal sealed class DanmakuCounters
{
    public long Received, Displayed, Merged, Filtered, Unsupported, NoSpace, Density, QueueFull, QueueExpired, Queued, ReflowRemoved, Shrunk;
    public int Pending;
    internal DanmakuCounters Copy(int pending) { DanmakuCounters copy = (DanmakuCounters)MemberwiseClone(); copy.Pending = pending; return copy; }
}

internal sealed partial class DanmakuRenderer
{
    internal Func<DateTime> Clock = delegate { return DateTime.UtcNow; };
    private DateTime Now { get { return Clock(); } }
    // 队列时限只跟随经过的时间，系统校时不能挤掉或长时间阻塞等待中的弹幕。
    private readonly Stopwatch _admissionTimer = Stopwatch.StartNew();
    internal Func<TimeSpan> AdmissionClock = null;
    private TimeSpan AdmissionNow { get { return AdmissionClock == null ? _admissionTimer.Elapsed : AdmissionClock(); } }
    private sealed class AdmissionItem
    {
        internal DanmakuItem Source, Item;
        internal long Sequence;
        internal string Key;
        internal int Count = 1, Priority;
        internal TimeSpan Enqueued, Expires;
    }
    private readonly DanmakuCounters _stats = new DanmakuCounters();
    private readonly List<AdmissionItem> _admission = new List<AdmissionItem>();
    private long _admissionSequence;
    private TimeSpan _nextAdmissionExpiry = TimeSpan.MaxValue;
    private TimeSpan? _lastAdmission;
    internal DanmakuCounters GetCounters() { return _stats.Copy(_admission.Count); }
    public string StatisticsText
    {
        get
        {
            return "进入排版器：" + _stats.Received + "　已显示：" + _stats.Displayed + "　合并：" + _stats.Merged
                + "\r\n屏蔽：" + _stats.Filtered + "　不支持：" + _stats.Unsupported
                + "\r\n待显示：" + _admission.Count + "　累计排队：" + _stats.Queued
                + "\r\n舍弃（空间 / 密度）：" + _stats.NoSpace + " / " + _stats.Density
                + "\r\n队列满：" + _stats.QueueFull + "　排队超时：" + _stats.QueueExpired
                + "\r\n重排移除：" + _stats.ReflowRemoved + "　拥挤缩小：" + _stats.Shrunk
                + "\r\n事件（接收 / 显示 / 合并 / 屏蔽 / 限流）：" + EventReceived + " / " + EventDisplayed + " / " + EventMerged + " / " + EventFiltered + " / " + EventDropped;
        }
    }
    private string MergeKey(DanmakuItem item, int? originalMode = null)
    {
        string text = item.Text ?? "";
        if (_config.NormalizeDuplicateText) text = NormalizeMergeText(text);
        return (originalMode ?? item.Mode) + "\u0001" + item.Color + "\u0001" + (item.FontSize > 0 ? item.FontSize : 25)
            + "\u0001" + item.AdvancedText + "\u0001" + BuildLabel(item, false) + "\u0001" + text
            + "\u0001" + (item.IsEmoticon ? item.EmoticonUrl : "");
    }
    private bool MergeActive(string key, int count)
    {
        FlyingDanmaku repeated;
        if (!_config.BlockDuplicate || !_recent.TryGetValue(key, out repeated) || repeated.Handle == null) return false;
        DateTime now = Now;
        // 收件早于本帧的 Advance，不能把新到的重复项并入本帧即将释放的固定弹幕。
        if (repeated.Fixed && now >= repeated.FixedUntil) { ForgetFlying(repeated); return false; }
        if (now < repeated.CreatedAt || (now - repeated.CreatedAt).TotalMilliseconds >= _config.DuplicateWindowMs) return false;
        int updated = Math.Min(9999, repeated.RepeatCount + count);
        if (updated != repeated.RepeatCount) { repeated.RepeatCount = updated; repeated.VisualDirty = true; }
        return true;
    }
    internal bool ImportantForDelay(DanmakuItem item)
    {
        return item.GuardLevel > 0 || item.Pinned || (_config.ShowTop && _rules.Any(item.Text, _config.PinKeywords))
            || _rules.Any(item.Text, _config.HighlightKeywords);
    }
    private int MessagePriority(DanmakuItem item)
    { return item.GuardLevel > 0 ? 3 : item.Pinned ? 2 : _rules.Any(item.Text, _config.HighlightKeywords) ? 1 : 0; }
    // One slot for each ordinary message that could actually be displayed
    // before its wait expires. The separate viewer delay is not rate debt.
    internal static int AdaptiveChatCapacity(int capacity, int waitMs, double rate)
    {
        if (double.IsNaN(rate) || double.IsInfinity(rate)) rate = 1;
        double slots = Math.Max(1, Math.Min(120, rate)) * Math.Max(0, Math.Min(1000, waitMs)) / 1000.0;
        return Math.Max(1, Math.Min(capacity, (int)Math.Ceiling(slots)));
    }
    internal static int FineDelay(int currentMs, int direction)
    { return (int)Math.Max(0L, Math.Min(15000L, (long)currentMs + Math.Sign(direction) * 100L)); }

    private double AdmissionRate
    {
        get
        {
            return _config.AdmissionPerSecond > 0 ? _config.AdmissionPerSecond
                : Math.Max(1, _config.MaxOnScreen / Math.Max(2f, _duration));
        }
    }
    private int WaitingCapacity
    {
        get
        {
            return _config.SmoothDanmaku && _config.AdmissionPerSecond == 0
                ? AdaptiveChatCapacity(_config.QueueCapacity, _config.QueueWaitMs, AdmissionRate)
                : _config.QueueCapacity;
        }
    }
    private bool RateBusy(int priority, TimeSpan now)
    {
        if (!_config.SmoothDanmaku || !_lastAdmission.HasValue || priority >= 2) return false;
        return (now - _lastAdmission.Value).Ticks < TimeSpan.TicksPerSecond / Math.Min(120, AdmissionRate);
    }
    private void Admitted()
    {
        _stats.Displayed++;
        _lastAdmission = AdmissionNow;
    }
    private void ReceiveDanmaku(DanmakuItem original)
    {
        if (original == null) return;
        _stats.Received++;
        if (original.Mode < 0 || original.Mode > 7) { _stats.Unsupported++; DroppedCount++; return; }
        if ((original.Mode == 7 && !_config.ShowAdvancedText) || (original.Mode != 7 && IsBlocked(original)))
        { _stats.Filtered++; return; }
        DanmakuItem source = PrepareDanmaku(original);
        if (source == null) { _stats.Unsupported++; DroppedCount++; return; }
        if (original.Mode == 7 && IsBlocked(source)) { _stats.Filtered++; return; }
        DanmakuItem item = ApplyPinRule(source);
        string key = _config.BlockDuplicate ? MergeKey(item) : null;
        if (MergeActive(key, 1)) { _stats.Merged++; return; }
        TimeSpan now = AdmissionNow;
        if (_config.BlockDuplicate)
            foreach (AdmissionItem pending in _admission)
                if (pending.Key == key && pending.Expires > now)
                { pending.Count = Math.Min(9999, pending.Count + 1); _stats.Merged++; return; }
        int priority = MessagePriority(item);
        bool density = RateBusy(priority, now);
        // An incoming burst should not repeatedly take the available slot
        // immediately before the older, more important messages are drained.
        if (_admission.Count > 0 && _config.SmoothDanmaku)
        {
            ExpireAdmission(now);
            if (_admission.Count > 0 && _admission[0].Priority >= priority) density = true;
        }
        if (!density && TryAdmit(item, key, 1)) { Admitted(); return; }
        EnqueueDanmaku(source, item, key, density, priority, now);
    }
    private void EnqueueDanmaku(DanmakuItem source, DanmakuItem item, string key, bool density, int priority, TimeSpan now)
    {
        if (_config.QueueWaitMs <= 0)
        { if (density) _stats.Density++; else _stats.NoSpace++; DroppedCount++; return; }
        int limit = WaitingCapacity;
        if (_admission.Count >= limit && !_config.SmoothDanmaku) ExpireAdmission(now);
        if (_admission.Count >= limit)
        {
            int weakest = _admission.Count - 1;
            while (weakest > 0 && _admission[weakest - 1].Priority == _admission[weakest].Priority) weakest--;
            // In automatic mode prefer recent, distinct chat to a backlog
            // that cannot fit on screen. Keep merged rows and pinned messages.
            if (priority == 0 && _admission[weakest].Priority == 0 && limit < _config.QueueCapacity)
            {
                while (weakest < _admission.Count && _admission[weakest].Count > 1) weakest++;
                if (weakest == _admission.Count) { _stats.QueueFull++; DroppedCount++; return; }
            }
            else if (_admission[weakest].Priority >= priority) { _stats.QueueFull++; DroppedCount++; return; }
            _admission.RemoveAt(weakest); _stats.QueueFull++; DroppedCount++;
        }
        AdmissionItem queued = new AdmissionItem();
        queued.Source = source; queued.Sequence = _admissionSequence++;
        queued.Item = item; queued.Key = key; queued.Priority = priority; queued.Enqueued = now;
        queued.Expires = queued.Enqueued + TimeSpan.FromMilliseconds(_config.QueueWaitMs);
        int index = _admission.Count;
        while (index > 0)
        {
            AdmissionItem earlier = _admission[index - 1];
            if (earlier.Priority > priority || (earlier.Priority == priority && earlier.Expires <= queued.Expires)) break;
            index--;
        }
        _admission.Insert(index, queued); _stats.Queued++;
        if (queued.Expires < _nextAdmissionExpiry) _nextAdmissionExpiry = queued.Expires;
    }
    private void ReconfigureAdmission()
    {
        if (_admission.Count == 0) return;
        TimeSpan wait = TimeSpan.FromMilliseconds(_config.QueueWaitMs);
        foreach (AdmissionItem pending in _admission)
        {
            if (pending.Enqueued + wait < pending.Expires) pending.Expires = pending.Enqueued + wait;
        }
        _nextAdmissionExpiry = TimeSpan.MinValue;
        ExpireAdmission(AdmissionNow);
        // A newly blocked entry must not evict a visible one when shrinking.
        // 先按原始方向过滤，再按新规则置顶。原有置顶副本不能替代原消息参与下一轮判断。
        _stats.Filtered += _admission.RemoveAll(pending => IsBlocked(pending.Source));
        foreach (AdmissionItem pending in _admission)
        {
            pending.Item = ApplyPinRule(pending.Source);
            pending.Key = _config.BlockDuplicate ? MergeKey(pending.Item) : null;
            pending.Priority = MessagePriority(pending.Item);
        }
        // 队列按优先级降序排列，同级优先保留先到的消息。
        if (_admission.Count > 1)
        {
            var ordered = _admission.OrderByDescending(row => row.Priority).ThenBy(row => row.Sequence).ToArray();
            _admission.Clear();
            _admission.AddRange(ordered);
        }
        int limit = WaitingCapacity;
        while (_admission.Count > limit)
        { _admission.RemoveAt(_admission.Count - 1); _stats.QueueFull++; DroppedCount++; }
    }
    private void ExpireAdmission(TimeSpan now)
    {
        if (now < _nextAdmissionExpiry) return;
        _nextAdmissionExpiry = TimeSpan.MaxValue;
        for (int i = _admission.Count - 1; i >= 0; i--)
        {
            TimeSpan deadline = _admission[i].Expires;
            if (now >= deadline) { _admission.RemoveAt(i); _stats.QueueExpired++; DroppedCount++; }
            else if (deadline < _nextAdmissionExpiry) _nextAdmissionExpiry = deadline;
        }
    }
    private void DrainAdmission()
    {
        if (_admission.Count == 0) return;
        TimeSpan now = AdmissionNow;
        ExpireAdmission(now);
        int attempts = 0, admitted = 0;
        int index = 0;
        while (index < _admission.Count && attempts++ < 8 && admitted < 2)
        {
            AdmissionItem pending = _admission[index];
            if (IsBlocked(pending.Item)) { _admission.RemoveAt(index); _stats.Filtered++; continue; }
            if (MergeActive(pending.Key, pending.Count)) { _admission.RemoveAt(index); _stats.Merged++; continue; }
            // Lower priorities share this same gate. Avoid rechecking every
            // rule and rasterising candidates while the frame is rate limited.
            if (RateBusy(pending.Priority, now)) break;
            if (!TryAdmit(pending.Item, pending.Key, pending.Count)) { index++; continue; }
            _admission.RemoveAt(index); Admitted(); admitted++;
        }
    }
}
