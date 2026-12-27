using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

internal static partial class LiveHub
{
    internal enum PotStartupState { Unknown, NoMedia, Ready }

    internal sealed class PotStartupObservation
    {
        private IntPtr window;
        private long since;
        private int observations;

        internal bool ShouldSwitch(IntPtr current, PotStartupState state, long elapsedMs)
        {
            if (current == IntPtr.Zero || current != window || state != PotStartupState.NoMedia)
            {
                window = current;
                since = elapsedMs;
                observations = 0;
            }
            if (current == IntPtr.Zero || state != PotStartupState.NoMedia) return false;
            return ++observations >= 5 && elapsedMs - since >= 3500;
        }
    }

    internal static List<BiliStreamCandidate> SameQualityPotCandidates(List<BiliStreamCandidate> choices)
    {
        var matching = new List<BiliStreamCandidate>();
        if (choices.Count == 0 || choices[0].Quality <= 0) return matching;
        int quality = choices[0].Quality;
        foreach (BiliStreamCandidate candidate in choices)
        {
            if (candidate.Quality != quality) continue;
            matching.Add(candidate);
            if (matching.Count == 3) break;
        }
        return matching;
    }

    private static string PotPlayerArguments(string url, string title, bool biliDirect)
    {
        // Direct Bilibili CDN requests require the public site origin. Keep
        // credentials and room-specific headers out of the player command.
        string arguments = "/new " + QuoteWindowsArg(url) + " /title=" + QuoteWindowsArg(title);
        return biliDirect ? arguments + " /referer=" + QuoteWindowsArg("https://live.bilibili.com/") : arguments;
    }

    private static Process StartResolvedPlayer(Target target, string player, ProcessStartInfo start, CancellationToken cancel)
    {
        var choices = target.PotBiliCandidates;
        target.PotBiliCandidates = null;
        cancel.ThrowIfCancellationRequested();
        Process process = Process.Start(start);
        if (process != null && player == "mpv")
        {
            RelayChannel.RegisterMpv(target, process);
            FollowDefaultAudioDevice(process, target);
        }
        else if (process != null && player == "potplayer" && target.Relayed)
        {
            RelayChannel.RegisterPotPlayer(target, process);
        }
        if (process == null || player != "potplayer" || choices == null || choices.Count < 2) return process;
        try
        {
            string path = Path.GetFullPath(start.FileName);
            for (int index = 1; index < choices.Count; index++)
            {
                cancel.ThrowIfCancellationRequested();
                if (!ShouldReplacePotCandidate(process, path, cancel)) break;
                cancel.ThrowIfCancellationRequested();
                process.Dispose();
                process = null;
                var alternative = BuildPlayerProcessStartInfo(player, path,
                    PotPlayerArguments(choices[index].Url, target.PotPlaybackTitle,
                        target.Platform == "bili" && !target.Relayed), null);
                process = Process.Start(alternative);
                if (process == null) break;
            }
            return process;
        }
        catch
        {
            if (process != null)
            {
                StopCapture(process);
                process.Dispose();
            }
            throw;
        }
    }

    private static bool ShouldReplacePotCandidate(Process process, string expectedPath, CancellationToken cancel)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            var samples = new PotStartupObservation();
            while (clock.ElapsedMilliseconds < 8500)
            {
                cancel.ThrowIfCancellationRequested();
                if (process.HasExited) return false;
                process.Refresh();
                IntPtr window = process.MainWindowHandle;
                PotStartupState state = IsPotPlayerWindow(window, process.Id)
                    ? ReadPotStartupState(window) : PotStartupState.Unknown;
                if (state == PotStartupState.Ready) return false;
                if (samples.ShouldSwitch(window, state, clock.ElapsedMilliseconds))
                {
                    if (process.HasExited || !string.Equals(PlayerProcessImagePath(process), expectedPath,
                        StringComparison.OrdinalIgnoreCase)) return false;
                    cancel.ThrowIfCancellationRequested();
                    process.Refresh();
                    if (process.MainWindowHandle != window || !IsPotPlayerWindow(window, process.Id)
                        || ReadPotStartupState(window) != PotStartupState.NoMedia || process.HasExited) return false;
                    return ConfirmPotExitForRetry(process.CloseMainWindow, delegate { return process.WaitForExit(1800); }, cancel);
                }
                if (cancel.WaitHandle.WaitOne(200)) cancel.ThrowIfCancellationRequested();
            }
        }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception ex) { Diagnostics.Report("PotPlayer 起播观察", ex); }
        return false;
    }

    internal static bool ConfirmPotExitForRetry(Func<bool> sendClose, Func<bool> waitForExit, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested || !sendClose()) return false;
        return waitForExit() && !cancel.IsCancellationRequested;
    }

    private static PotStartupState ReadPotStartupState(IntPtr window)
    {
        ulong state;
        if (!TryReadPotStatus(window, out state)) return PotStartupState.Unknown;
        return state == 0 ? PotStartupState.NoMedia : PotStartupState.Ready;
    }
}
