using System;
using System.Drawing;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private static readonly Regex SharedRoomLinks = new Regex(
        @"(?<![A-Za-z0-9./_@-])(?:https?://|(?=(?:b23\.tv|v\.(?:douyin|iesdouyin)\.com)/))[^\s，。；、！？：（）【】《》“”‘’<>""'()\[\]{}]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed class RoomInputTextBox : TextBox
    {
        private const int PasteMessage = 0x0302;
        private bool composing;
        internal Action<bool> Submit;

        protected override bool IsInputKey(Keys key)
        {
            return (key & Keys.KeyCode) == Keys.Enter || base.IsInputKey(key);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (!composing && e.KeyCode == Keys.Enter)
            {
                e.Handled = e.SuppressKeyPress = true;
                if (Submit != null && (e.KeyData == Keys.Enter || e.KeyData == (Keys.Shift | Keys.Enter))) Submit(e.Shift);
            }
            base.OnKeyDown(e);
        }

        private bool PasteMultilineShare()
        {
            if (ReadOnly) return false;
            string clipboard;
            try { clipboard = Clipboard.GetText(TextDataFormat.UnicodeText); }
            catch (ExternalException) { return false; }
            if (string.IsNullOrEmpty(clipboard) || clipboard.IndexOfAny(new[] { '\r', '\n' }) < 0) return false;
            SelectedText = clipboard.Replace('\r', ' ').Replace('\n', ' ');
            return true;
        }

        protected override bool ProcessCmdKey(ref Message message, Keys key)
        {
            if ((key == (Keys.Control | Keys.V) || key == (Keys.Shift | Keys.Insert)) && PasteMultilineShare())
                return true;
            return base.ProcessCmdKey(ref message, key);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x010D) composing = true;       // WM_IME_STARTCOMPOSITION
            if (message.Msg == 0x010E || message.Msg == 0x0008) composing = false;
            if (message.Msg != PasteMessage || !PasteMultilineShare()) base.WndProc(ref message);
        }
    }

    private static string FavoriteShareLink(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 4096) return null;
        foreach (Match match in SharedRoomLinks.Matches(text))
        {
            string link = match.Value.TrimEnd(',', ';', '.', '!', '?');
            if (!link.Contains("://")) link = "https://" + link;
            Uri uri;
            if (!Uri.TryCreate(link, UriKind.Absolute, out uri) || !uri.IsDefaultPort || uri.UserInfo.Length != 0) continue;
            if (SharedRoomTarget(uri) != null && !string.Equals(text.Trim(), link, StringComparison.Ordinal)) return uri.AbsoluteUri;
            if (Regex.IsMatch(uri.AbsolutePath, @"^/[A-Za-z0-9_-]{1,128}/?$")
                && (uri.Host == "b23.tv" || uri.Host == "v.douyin.com" || uri.Host == "v.iesdouyin.com"))
                return new UriBuilder(uri) { Scheme = "https", Port = -1, Fragment = "" }.Uri.AbsoluteUri;
        }
        return null;
    }

    private static Target SharedRoomTarget(Uri uri)
    {
        string platform;
        var canonical = new UriBuilder(uri) { Scheme = "https", Port = -1, Query = "", Fragment = "" };
        if (uri.Host == "www.douyin.com") canonical.Host = "live.douyin.com";
        Uri address = canonical.Uri;
        bool aliasHost = address.Host == "huya.com" || address.Host == "www.huya.com" || address.Host == "m.huya.com"
            || address.Host == "douyu.com" || address.Host == "www.douyu.com" || address.Host == "m.douyu.com";
        if (LookupUrls.Room(address, out platform)
            || (aliasHost && Regex.IsMatch(address.AbsolutePath, @"^/[A-Za-z0-9_-]{1,64}/?$")))
            return Parse(address.AbsoluteUri, "bili");
        return null;
    }

    private static Tuple<Target, string> ResolveFavoriteShare(string link, CancellationToken token)
    {
        Uri uri = new Uri(link);
        Target target = SharedRoomTarget(uri);
        if (target != null) return Tuple.Create(target, target.Room);
        if (uri.Host == "b23.tv")
        {
            target = ResolveBiliShare(uri, ReadBiliShareRedirect, token);
            return Tuple.Create(target, target.Room);
        }
        LookupCandidate result = new LookupVerifier().ShareRoomCore(link, token, false);
        string room = result.direct_input && LookupData.Digits(result.room_id) ? "douyin:" + result.room_id : LookupData.VerifiedRoomKey(result);
        target = Parse(room, "douyin");
        if (target == null) throw new LookupFailure("blocked", "未找到可播放的抖音网页房间，请复制完整直播间链接。");
        return Tuple.Create(target, string.IsNullOrWhiteSpace(result.display_name) ? target.Room : result.display_name);
    }

    private static Target ResolveBiliShare(Uri uri, Func<Uri, CancellationToken, string> redirect, CancellationToken token)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(8000);
            for (int hop = 0; hop <= 4; hop++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (!LookupUrls.Basic(uri)) break;
                if (uri.Host == "live.bilibili.com")
                {
                    Target target = SharedRoomTarget(uri);
                    if (target != null) return target;
                    break;
                }
                if (uri.Host != "b23.tv" || hop == 4) break;
                Uri next;
                string location = redirect(uri, deadline.Token);
                if (string.IsNullOrEmpty(location) || !Uri.TryCreate(uri, location, out next)) break;
                uri = next;
            }
        }
        throw new LookupFailure("url", "这条 B 站短链未指向直播间，请复制直播间的完整链接。");
    }

    private static string ReadBiliShareRedirect(Uri uri, CancellationToken token)
    {
        var request = (HttpWebRequest)WebRequest.Create(uri);
        request.AllowAutoRedirect = false;
        request.Timeout = 4000;
        request.UserAgent = "Mozilla/5.0";
        using (token.Register(request.Abort))
        {
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode >= 300 && (int)response.StatusCode < 400 ? response.Headers["Location"] : null;
            }
            catch (WebException)
            {
                token.ThrowIfCancellationRequested();
                throw new LookupFailure("network", "B 站短链暂时无法访问，请检查网络或粘贴完整直播间链接。");
            }
        }
    }

    private sealed partial class LauncherUi
    {
        private CancellationTokenSource favoriteShareRequest;
        private int playbackInputRevision;
        private bool pickingPlaybackTool;

        private void CancelFavoriteShare()
        {
            var request = favoriteShareRequest;
            if (request == null) return;
            favoriteShareRequest = null;
            request.Cancel();
            cancelLaunch.Enabled = currentLaunch != null;
            status.Text = "已取消分享解析";
        }

        private async void OpenFavoriteShare(string link)
        {
            if (favoriteShareRequest != null || currentLaunch != null || pickingPlaybackTool) return;
            var request = new CancellationTokenSource();
            favoriteShareRequest = request;
            cancelLaunch.Enabled = true;
            status.ForeColor = ModernTheme.TextSecondary;
            status.Text = "正在解析分享链接…";
            Tuple<Target, string> result;
            try
            {
                result = await Task.Run(() => ResolveFavoriteShare(link, request.Token));
                if (!ReferenceEquals(favoriteShareRequest, request) || form.IsDisposed || workbenchPage != "favorites") return;
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(favoriteShareRequest, request) && !form.IsDisposed)
                {
                    status.ForeColor = ModernTheme.Danger;
                    status.Text = ex is OperationCanceledException ? "分享解析超时，请重试。" :
                        ex is LookupFailure ? ex.Message : "分享解析失败，请检查链接或重试。";
                }
                return;
            }
            finally
            {
                if (ReferenceEquals(favoriteShareRequest, request))
                {
                    favoriteShareRequest = null;
                    if (!form.IsDisposed) cancelLaunch.Enabled = currentLaunch != null;
                }
                request.Dispose();
            }
            status.Text = "已解析到 " + PlatformName(result.Item1.Platform) + " 房间 " + result.Item1.Room;
            ShowFavoriteShareResult(result.Item1, result.Item2);
        }

        private void ShowFavoriteShareResult(Target target, string name)
        {
            using (var dialog = new Form { Text = "分享链接解析结果", StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false,
                AutoScaleMode = AutoScaleMode.Font, ClientSize = new Size(Px(440), Px(138)), BackColor = ModernTheme.Surface })
            {
                var caption = WorkbenchLabel("sharedRoom", PlatformName(target.Platform) + " · 房间 " + target.Room
                    + (name == target.Room ? "" : "\r\n" + name), false);
                caption.SetBounds(Px(16), Px(13), Px(410), Px(57));
                var mpv = WorkbenchButton("sharePlayMpv", "用 mpv 播放", delegate { dialog.DialogResult = DialogResult.Yes; });
                var pot = WorkbenchButton("sharePlayPot", "用 PotPlayer 播放", delegate { dialog.DialogResult = DialogResult.No; });
                var save = WorkbenchButton("shareFavorite", "加入收藏", delegate { dialog.DialogResult = DialogResult.OK; });
                var cancel = WorkbenchButton("shareCancel", "取消", delegate { dialog.DialogResult = DialogResult.Cancel; });
                mpv.SetBounds(Px(16), Px(85), Px(93), Px(34));
                pot.SetBounds(Px(116), Px(85), Px(130), Px(34));
                save.SetBounds(Px(253), Px(85), Px(85), Px(34));
                cancel.SetBounds(Px(345), Px(85), Px(78), Px(34));
                dialog.Controls.AddRange(new Control[] { caption, mpv, pot, save, cancel });
                dialog.CancelButton = cancel;
                dialog.ActiveControl = cancel;
                DialogResult action = dialog.ShowDialog(form);
                if (action != DialogResult.Yes && action != DialogResult.No && action != DialogResult.OK) return;
                input.Text = target.Platform + ":" + target.Room;
                if (action == DialogResult.OK) AddFavorite(target, name);
                else Launch(action == DialogResult.Yes ? "mpv" : "potplayer");
            }
        }
    }
}
