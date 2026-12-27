using System;
using System.Threading;

internal static partial class LiveHub
{
    private sealed class PlaybackLoginRequired : InvalidOperationException
    {
        internal PlaybackLoginRequired(string message) : base(message) { }
    }

    [ThreadStatic] private static Action<bool> verificationWindow;

    // A failed launch cannot be revived by a later sign-in or a badge refresh.
    // Keep only the launch choices, never a stream URL, PID or old relay.
    private sealed class VerificationAttempt
    {
        private readonly int initialRevision;
        private readonly CancellationTokenSource source;
        private int active;
        internal VerificationAttempt(int revision, CancellationTokenSource request)
        {
            initialRevision = revision;
            source = request;
        }
        // The UI can edit the field before, during or just after a browser
        // challenge. Do not change the normal non-interactive launch policy.
        internal void Enter() { Interlocked.Exchange(ref active, 1); }
        internal void Recheck(int revision)
        {
            if (Volatile.Read(ref active) != 0 && revision != initialRevision) source.Cancel();
        }
    }

    private sealed class VerificationReturn
    {
        internal Target Room;
        internal string Player, Stamp, PendingStamp;
        internal long Started;
        internal int Revision;

        internal bool Current(long now, int revision)
        {
            return Room != null && Room.Platform == "douyin" && Revision == revision &&
                now >= Started && now - Started < 600000;
        }

        internal bool Confirm(long now, int revision, string state, string stamp)
        {
            if (!Current(now, revision) || state != "valid" || string.IsNullOrEmpty(PendingStamp)
                || PendingStamp != stamp) return false;
            Stamp = stamp;
            PendingStamp = null;
            return true;
        }

        internal bool CanResume(long now, int revision, string stamp)
        {
            return !string.IsNullOrEmpty(Stamp) && Stamp == stamp && Current(now, revision);
        }
    }

    private sealed partial class LauncherUi
    {
        private VerificationAttempt verificationAttempt;
        private int roomEditRevision;
        private VerificationReturn verificationReturn;
        private bool verifyingAccount;

        private bool OfferPlaybackLogin
        {
            get
            {
                if (verifyingAccount || currentLaunch != null || !CanStartPlayback) return false;
                if (verificationReturn != null && verificationReturn.Current(PlaybackMs(), playbackInputRevision)) return true;
                PlaybackSession selected = workbenchPage == "sessions" ? SelectedPlaybackSession() : null;
                return selected != null && !selected.Ended && !selected.UserStopped
                    && selected.Target.Platform == "douyin" && selected.DisplayState == "等待网页验证";
            }
        }

        private void RefreshVerificationReturn()
        {
            var retry = verificationReturn;
            if (retry == null || verifyingAccount) return;
            if (!retry.Current(PlaybackMs(), playbackInputRevision))
            {
                verificationReturn = null;
                return;
            }
            if (retry.PendingStamp == null) return;
            var health = LoginHealth.Get("douyin");
            if (retry.Confirm(PlaybackMs(), playbackInputRevision, health.State, health.Stamp))
            {
                status.ForeColor = ModernTheme.Success;
                status.Text = "验证成功 · 抖音 " + retry.Room.Room + " · 可按原选项继续";
            }
            else if (health.State != "checking" && retry.PendingStamp != health.Stamp)
                verificationReturn = null;
        }

        private void RequestPlaybackLogin()
        {
            if (!OfferPlaybackLogin) return;
            var retry = verificationReturn;
            if (retry != null && !retry.Current(PlaybackMs(), playbackInputRevision)) retry = verificationReturn = null;
            if (retry != null && retry.Stamp != null)
            {
                verificationReturn = null;
                if (retry.CanResume(PlaybackMs(), playbackInputRevision, LoginHealth.ReadLocal("douyin").Stamp))
                {
                    LaunchTarget(retry.Room, retry.Player);
                    return;
                }
                status.Text = "登录或房间已变更，未重新打开旧直播。";
                SyncWorkbenchActions();
                return;
            }
            verifyingAccount = true;
            bool saved;
            try { saved = PlatformLogin.Show(form, "douyin"); }
            finally { verifyingAccount = false; }
            if (form.IsDisposed || form.Disposing) return;
            if (saved && retry != null && ReferenceEquals(retry, verificationReturn))
                retry.PendingStamp = LoginHealth.ReadLocal("douyin").Stamp;
            var health = saved ? LoginHealth.Get("douyin") : null;
            if (saved && (health == null || health.State != "valid" || string.IsNullOrEmpty(health.Stamp)))
            {
                LoginHealth.RequestCheck("douyin", true);
                status.Text = "登录待确认。验证成功后可继续，若长时间未完成请到账号页复核。";
            }
            else if (saved && retry != null && ReferenceEquals(retry, verificationReturn) &&
                retry.Confirm(PlaybackMs(), playbackInputRevision, health.State, health.Stamp))
            {
                status.ForeColor = ModernTheme.Success;
                status.Text = "验证成功 · 抖音 " + retry.Room.Room + " · 可按原选项继续";
            }
            else
            {
                if (saved) verificationReturn = null;
                status.Text = saved ? "登录已保存。仍在等待验证的中转会自动重试。" : "已取消登录，未启动新播放。";
            }
            SyncWorkbenchActions();
        }
    }
}
