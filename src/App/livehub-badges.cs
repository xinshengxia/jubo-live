using System;
using System.Collections.Generic;

// First checks advance ahead of retries; within each priority, older checks win.
internal sealed class BadgeScheduler
{
    private const int MaxInFlight = 4;
    private const int FreshMinutes = 2;
    private const int UnknownRetrySeconds = 20;

    private sealed class Attempt
    {
        internal DateTime LastResult;
        internal DateTime Due;
        internal int Failures;
    }

    private readonly Dictionary<string, Attempt> attempts = new Dictionary<string, Attempt>(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> nextPlatformStart = new Dictionary<string, DateTime>(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> platformCooldown = new Dictionary<string, DateTime>(StringComparer.Ordinal);
    private readonly HashSet<string> pending = new HashSet<string>(StringComparer.Ordinal);
    private DateTime nextStart;
    private bool lastWasReminder;

    internal bool IsPending(string room) { return pending.Contains(room); }

    internal bool CanStartPlatform(string platform, DateTime now)
    {
        return pending.Count < MaxInFlight && now >= nextStart && PlatformReady(platform, now);
    }

    private bool PlatformReady(string platform, DateTime now)
    {
        DateTime allowed;
        return (!nextPlatformStart.TryGetValue(platform, out allowed) || now >= allowed)
            && (!platformCooldown.TryGetValue(platform, out allowed) || now >= allowed);
    }

    internal string TryStart(IList<string> orderedKeys, ISet<string> visible, DateTime now)
    {
        return TryStartWithReminders(orderedKeys, visible, null, now);
    }

    internal string TryStartWithReminders(IList<string> orderedKeys, ISet<string> visible,
        ISet<string> reminders, DateTime now)
    {
        if (pending.Count >= MaxInFlight || now < nextStart) return null;
        string best = null, bestPlatform = null;
        int bestPriority = int.MaxValue;
        DateTime oldest = DateTime.MaxValue;
        foreach (string key in orderedKeys)
        {
            if (pending.Contains(key)) continue;
            string platform = PlatformOf(key);
            if (!PlatformReady(platform, now)) continue;
            Attempt prior;
            bool visited = attempts.TryGetValue(key, out prior);
            if (visited && now < prior.Due) continue;
            // A long first sweep must not postpone an opt-in reminder for
            // hours. Alternate that priority with regular checks under load.
            int priority = (visited ? 3 : 0) + (visible.Contains(key) ? 0 : 2);
            if (!lastWasReminder && reminders != null && reminders.Contains(key)) priority = Math.Min(priority, 1);
            DateTime lastResult = visited ? prior.LastResult : DateTime.MinValue;
            if (priority > bestPriority || (priority == bestPriority && lastResult >= oldest)) continue;
            best = key; bestPlatform = platform; bestPriority = priority; oldest = lastResult;
            if (priority == 0) break;
        }
        if (best != null)
        {
            lastWasReminder = reminders != null && reminders.Contains(best);
            pending.Add(best);
            nextStart = now.AddMilliseconds(150);
            nextPlatformStart[bestPlatform] = now.AddMilliseconds(500);
        }
        return best;
    }

    internal bool Finish(string key, DateTime began, DateTime now, bool unknown, bool rateLimited, bool current)
    {
        pending.Remove(key);
        Attempt prior;
        if (!current || (attempts.TryGetValue(key, out prior) && prior.LastResult > began)) return false;
        Observe(key, now, unknown, rateLimited);
        return true;
    }

    internal void Observe(string key, DateTime now, bool unknown, bool rateLimited)
    {
        Attempt result;
        if (!attempts.TryGetValue(key, out result)) attempts.Add(key, result = new Attempt());
        result.LastResult = now;
        result.Failures = unknown ? Math.Min(5, result.Failures + 1) : 0;
        int jitter = (StringComparer.Ordinal.GetHashCode(key) & int.MaxValue) % 5;
        result.Due = unknown ? now.AddSeconds((UnknownRetrySeconds << (result.Failures - 1)) + jitter) : now.AddMinutes(FreshMinutes);
        if (rateLimited) platformCooldown[PlatformOf(key)] = now.AddSeconds(20 + jitter);
    }

    internal void RetainCandidates(ISet<string> keys)
    {
        foreach (string key in new List<string>(attempts.Keys))
            if (!keys.Contains(key)) attempts.Remove(key);
    }

    private static string PlatformOf(string key)
    {
        int delimiter = key.IndexOf(':');
        return delimiter < 0 ? key : key.Substring(0, delimiter);
    }
}
