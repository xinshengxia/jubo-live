using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private static PlaybackReading ReadHealthSample(PlaybackSession session)
    {
        int pid = session.PlayerProcessId;
        try
        {
            if (pid <= 0 || session.Process == null || session.Process.HasExited || session.Process.Id != pid ||
                session.Process.StartTime.ToUniversalTime() != session.PlayerStartedUtc) return null;
            var r = session.Target.Relayed ? ReadRelayFlow(session.Target.SessionId)
                : new PlaybackReading { At = PlaybackMs() };
            if (r == null) return null;
            bool valid = session.Player == "potplayer"
                ? ReadPotClock(FindPotPlayerWindow(pid), pid, r)
                : ReadMpvClock(r, SessionRoomStatePath(session.Target), pid, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return valid && !session.Process.HasExited ? r : null;
        }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static string HealthDetails(PlaybackSession session)
    {
        if (session.Ended || PlaybackDetached(session) || !session.Target.Relayed) return "";
        var health = session.Health;
        var r = health.Last;
        if (r == null) return health.Status;
        if (PlaybackMs() - r.At > 5000) return "等待有效采样";
        string result = health.Status;
        if (CanJumpLive(session)) result += " · 本机积压 " + LiveLag(session, r.Generation);
        if (health.Tail >= 0) result += " · 距时移尾部 " + (health.Tail / 1000.0).ToString("0.0", MetricCulture) + " s";
        if (health.RecoveryMs >= 0) result += " · 恢复用时 " + (health.RecoveryMs / 1000.0).ToString("0.0", MetricCulture) + " s";
        return result + "\r\n视频 " + r.Video + " 帧 · 送出 " + (r.Bytes / 1048576.0).ToString("0.0", MetricCulture)
            + " MiB · 上次视频/送出 " + (r.VideoAge < 0 ? "—" : r.VideoAge.ToString()) + "/"
            + (r.SentAge < 0 ? "—" : r.SentAge.ToString()) + " ms · 写入 当前/上次/最长 "
            + (r.Writing < 0 ? "—" : r.Writing.ToString()) + "/" + r.LastWrite + "/" + r.MaxWrite
            + " ms · 超时 " + r.Timeouts + " 次" + (r.Disconnected ? " · " + r.State : "");
    }

    private static Target ReplacementTarget(Target original, long now)
    {
        return new Target {
            Platform = original.Platform, Room = original.Room, Url = original.Url, SessionId = NewSessionId(),
            Quality = original.Quality, DanmakuMode = original.DanmakuMode, BufferMode = original.BufferMode,
            MonitorRoom = original.MonitorRoom, RelayBiliFlv = original.RelayBiliFlv, MpvEnhancement = original.MpvEnhancement,
            Economical = original.Economical, PotResume = original.PotResume, RecoveryStarted = now,
            MpvOutputDevice = original.MpvOutputDevice, RoomScMode = original.RoomScMode
        };
    }

    private sealed partial class LauncherUi
    {
        private ModernButton healthLink, recoverPlayer, ignorePlayer;
        private Label healthReason;
        private PlaybackSession firstAlert, shownAlert;
        private long shownSerial;
        private bool showHealthLink;

        private void BuildPlaybackHealth(Panel page)
        {
            healthLink = WorkbenchButton("workbenchHealthLink", "查看播放异常", ShowFirstAlert);
            healthLink.Style = ModernButton.Kind.Primary;
            workbenchFooter.Controls.Add(healthLink);
            healthLink.Visible = false;
            healthReason = WorkbenchLabel("workbenchHealthReason", "", false);
            WorkbenchFont(healthReason, 12, FontStyle.Bold);
            recoverPlayer = WorkbenchButton("workbenchRecoverPlayer", "恢复此直播", delegate { ResolveAlert(true); });
            recoverPlayer.Style = ModernButton.Kind.Primary;
            ignorePlayer = WorkbenchButton("workbenchIgnorePlayer", "忽略这次", delegate { ResolveAlert(false); });
            enhanceTip.SetToolTip(recoverPlayer, "仅关闭这场直播并按原选项重开，可能跳过部分内容。");
            page.Controls.AddRange(new Control[] { healthReason, recoverPlayer, ignorePlayer });
            healthReason.Visible = recoverPlayer.Visible = ignorePlayer.Visible = false;
        }

        private static long CurrentAlert(PlaybackSession session)
        {
            if (session == null || session.Ended || session.UserStopped || PlaybackDetached(session) || session.LiveState == RoomStateKind.Offline
                || session.PlaybackPhase == "retrying") return 0;
            return session.Health.Alert(PlaybackMs());
        }

        private void ShowFirstAlert()
        {
            var session = firstAlert;
            if (CurrentAlert(session) == 0) { UpdateSessionActions(); return; }
            SelectWorkbenchPage("sessions");
            sessionsList.SelectedIndices.Clear();
            foreach (ListViewItem item in sessionsList.Items)
                if (ReferenceEquals(item.Tag, session))
                {
                    item.Selected = item.Focused = true;
                    item.EnsureVisible();
                    break;
                }
            UpdateSessionActions();
        }

        private void RefreshHealthActions(PlaybackSession selected)
        {
            if (healthLink == null) return;
            firstAlert = sessions.Find(delegate(PlaybackSession s) { return CurrentAlert(s) != 0; });
            bool link = firstAlert != null && !workbenchStatusCancelVisible;
            long serial = CurrentAlert(selected);
            bool change = link != showHealthLink || serial != shownSerial || (serial != 0 && selected != shownAlert);
            showHealthLink = healthLink.Visible = link;
            shownSerial = serial;
            shownAlert = serial == 0 ? null : selected;
            healthReason.Visible = recoverPlayer.Visible = ignorePlayer.Visible = serial != 0;
            if (serial != 0)
            {
                healthReason.Text = selected.Health.Status;
                ignorePlayer.Text = selected.Health.Last.Mode == "paused" ? "保持暂停" : "忽略这次";
                recoverPlayer.Enabled = !closingSession && currentLaunch == null && !pickingPlaybackTool;
                ignorePlayer.Enabled = !closingSession;
            }
            if (change && workbenchReady) LayoutWorkbench(true);
        }

        private int LayoutHealthActions(int y, int width)
        {
            if (shownSerial == 0) return y;
            healthReason.SetBounds(0, y, width, Px(26));
            y += Px(28);
            recoverPlayer.SetBounds(0, y, Px(112), Px(30));
            ignorePlayer.SetBounds(Px(120), y, Px(110), Px(30));
            return y + Px(38);
        }

        private void ResolveAlert(bool reopenStream)
        {
            PlaybackSession session = shownAlert;
            long serial = shownSerial;
            if (serial == 0 || closingSession || !ReferenceEquals(SelectedPlaybackSession(), session)
                || (reopenStream && (currentLaunch != null || pickingPlaybackTool)) || CurrentAlert(session) != serial
                || !sessions.Contains(session)) { UpdateSessionActions(); return; }
            if (reopenStream)
            {
                // Revalidate before stopping a process. The owner may have changed
                // media, resumed, or started a new relay connection since the poll.
                var last = session.Health.Last;
                var fresh = ReadHealthSample(session);
                if (fresh == null || fresh.Connection != last.Connection || fresh.Generation != last.Generation
                    || fresh.Position != last.Position || fresh.Mode != last.Mode || fresh.State != last.State
                    || fresh.Writing >= 1000 || (!fresh.Disconnected && (fresh.VideoAge < 0 || fresh.VideoAge >= 2000
                        || fresh.SentAge < 0 || fresh.SentAge >= 2000)))
                {
                    session.Health.Reset();
                    RefreshSessions();
                    return;
                }
            }
            if (!session.Health.Claim(serial, PlaybackMs())) { UpdateSessionActions(); return; }
            if (reopenStream) CloseSelectedPlayback(true);
            else RefreshSessions();
        }

        private void PollPlaybackHealth()
        {
            foreach (PlaybackSession session in sessions)
            {
                if (session.Ended || session.UserStopped || PlaybackDetached(session) || session.SamplingHealth
                    || (!session.Target.Relayed && !session.HistoryRecorded)) continue;
                session.SamplingHealth = true;
                long began = PlaybackMs();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    var reading = ReadHealthSample(session);
                    try
                    {
                        form.BeginInvoke((MethodInvoker)delegate
                        {
                            session.SamplingHealth = false;
                            if (session.Ended || session.UserStopped || PlaybackDetached(session) || !sessions.Contains(session)) return;
                            long now = PlaybackMs();
                            if (now - began >= 2000 || session.LiveState == RoomStateKind.Offline ||
                                session.PlaybackPhase == "retrying") reading = null;
                            string post = session.Trace.Record(now, reading, session.Target.Relayed);
                            if (post != null)
                            {
                                ThreadPool.QueueUserWorkItem(delegate
                                {
                                    BoundedLog.TryAppend(SyncMarkLogPath(), post);
                                });
                            }
                            // A direct stream has no upstream/transfer evidence.
                            if (!session.Target.Relayed) return;
                            long before = session.Health.Alert(now);
                            string report = session.Health.Observe(session.Player == "potplayer", now, reading);
                            if (report != null)
                            {
                                string message = session.Player + " " + report;
                                ThreadPool.QueueUserWorkItem(delegate
                                {
                                    BoundedLog.TryAppend(Path.Combine(LogsDirectory(), "playback-health.log"), message);
                                });
                            }
                            if (session.Health.Alert(now) != before) RefreshSessions();
                            else if (ReferenceEquals(session, SelectedPlaybackSession())) UpdateSessionActions();
                        });
                    }
                    catch (InvalidOperationException ex)
                    {
                        if (!form.IsDisposed && !form.Disposing) Diagnostics.Report("回送播放采样", ex);
                    }
                });
            }
        }
    }
}
