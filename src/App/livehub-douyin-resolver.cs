using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static partial class LiveHub
{
    // Optional local integration. No discovery of other installations or account stores.
    // The user-bound setting names an approved executable, its digest and the data
    // directory that program normally uses. Only the Rust program reads its own login.
    private sealed class DouyinCompanion
    {
        internal string Exe, Data, Digest;
    }

    internal const string DouyinLoginRepairMessage =
        "当前 Windows 用户无法读取已保存的抖音登录信息。请到「账号与登录」重新登录抖音，再打开直播。";

    private static string DouyinFileDigest(Stream stream)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    private static bool LocalResolverPath(string path)
    {
        return !string.IsNullOrEmpty(path) && path.Length < 1024 && Regex.IsMatch(path, @"\A[A-Za-z]:\\")
            && path.IndexOfAny(new[] { '\r', '\n', '\0', '"' }) < 0 && path.IndexOf(':', 2) < 0
            && string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
    }

    private static bool NeedsDouyinLoginRepair()
    {
        if (SelfTestMode || string.IsNullOrEmpty(RuntimeDir)) return false;
        LoginHealth.Evidence evidence = LoginHealth.ReadLocal("douyin");
        if (!evidence.CannotDecrypt) return false;
        // An unreadable legacy mirror must not override a usable scoped login.
        return !DouyinGuard.IsLoggedIn(PlatformLogin.CookieHeaderForUri(new Uri(DouyinPagePrefix)));
    }

    internal static string DouyinCompanionFile()
    {
        return Path.Combine(RuntimeDir, "douyin-resolver.dpapi");
    }

    private static void SetDouyinCompanionEnabled(bool enabled)
    {
        string on = DouyinCompanionFile(), off = on + ".off";
        LocalData.RequireOrdinaryPath(on);
        LocalData.RequireOrdinaryPath(off);
        File.Move(enabled ? off : on, enabled ? on : off);
        lock (DouyinGate) { DouyinCachedRooms.Clear(); }
    }

    private static DouyinCompanion ConfiguredDouyinCompanion()
    {
        if (SelfTestMode || string.IsNullOrEmpty(RuntimeDir)) return null;
        string config = DouyinCompanionFile();
        if (!File.Exists(config)) return null;
        try
        {
            string login = DouyinGuard.CookiesPath();
            string scoped = CredentialCookies.SidecarPath(login);
            if (!File.Exists(login) || !File.Exists(scoped) || !NeedsDouyinLoginRepair()) return null;
            LocalData.RequireOrdinaryPath(config);
            LocalData.RequireOrdinaryPath(login);
            LocalData.RequireOrdinaryPath(scoped);
            if (new FileInfo(config).Length > 16384 || new FileInfo(scoped).Length > 2 * 1024 * 1024) return null;
            byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(config),
                Encoding.UTF8.GetBytes("JuboLive.DouyinResolver.v1"), DataProtectionScope.CurrentUser);
            var record = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(bytes));
            if (record == null || record.Count != 4) return null;
            var settings = new DouyinCompanion { Exe = record["exe"], Data = record["data"], Digest = record["sha256"] };
            if (!LocalResolverPath(settings.Exe) || !LocalResolverPath(settings.Data)
                || !string.Equals(Path.GetFileName(settings.Exe), "live-hub-rust.exe", StringComparison.OrdinalIgnoreCase)
                || !Regex.IsMatch(settings.Digest ?? "", @"\A[0-9a-fA-F]{64}\z")
                || !File.Exists(settings.Exe) || !File.Exists(Path.Combine(settings.Data, "state.json"))) return null;
            // A new C# login, restored backup or logout invalidates this local permission.
            using (var stream = File.OpenRead(scoped))
                if (!string.Equals(record["scope"], DouyinFileDigest(stream), StringComparison.OrdinalIgnoreCase)) return null;
            return settings;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Douyin resolver configuration unavailable: " + ex.GetType().Name);
            return null;
        }
    }

    private static string DouyinResolverArguments(string room, string quality, string data)
    {
        if (room == null || !Regex.IsMatch(room, @"\A[0-9]{1,32}\z") || !LocalResolverPath(data)) return null;
        string tier = NormalizeQuality(quality);
        return "--data-dir " + QuoteWindowsArg(data) + " resolve douyin:" + room + " --quality " + (tier == "smooth" ? "low" : tier);
    }

    private static bool IsDouyinFirstAddress(string url)
    {
        Uri uri;
        return !string.IsNullOrWhiteSpace(url) && url.Length <= 4096
            && !Regex.IsMatch(url, @"[\x00-\x20\x7f\\]") && Uri.TryCreate(url, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment)
            && uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.EndsWith(".douyincdn.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.EndsWith(".flv", StringComparison.OrdinalIgnoreCase) && IsSafeRemoteHttpUrlSyntax(url);
    }

    private static string ParseDouyinResolverReply(string json, out string title)
    {
        title = null;
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16384) return null;
        var result = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 6 }
            .Deserialize<Dictionary<string, object>>(json);
        object raw, text, extra;
        if (result == null || result.Count != 3 || !result.TryGetValue("url", out raw)
            || !result.TryGetValue("title", out text) || !result.TryGetValue("headers", out extra)) return null;
        var headers = extra as Dictionary<string, object>;
        if (headers == null) return null;
        foreach (string key in headers.Keys)
            if (!string.Equals(key, "user-agent", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(key, "referer", StringComparison.OrdinalIgnoreCase)) return null;
        // Never forward headers from the helper. The existing relay applies its
        // own destination policy, DNS checks and redirect rules on each request.
        string url = raw as string;
        if (!IsDouyinFirstAddress(url)) return null;
        string value = text as string;
        if (value != null && value.Length <= 320 && !Regex.IsMatch(value, @"[\p{Cc}]")) title = value.Trim();
        return url;
    }

    private static string ReadDouyinFirstAddress(Stream input)
    {
        var bytes = new byte[4097];
        int length = 0;
        while (length < bytes.Length)
        {
            int n = input.Read(bytes, length, bytes.Length - length);
            if (n == 0) break;
            length += n;
        }
        if (length == 0 || length == bytes.Length) return null;
        string first;
        try { first = new UTF8Encoding(false, true).GetString(bytes, 0, length); }
        catch (DecoderFallbackException) { return null; }
        return IsDouyinFirstAddress(first) ? first : null;
    }

    private static void AcceptDouyinFirstAddress(Stream input, string room, bool assisted)
    {
        string first = ReadDouyinFirstAddress(input);
        if (first == null || (assisted && ConfiguredDouyinCompanion() == null) || GuardRelayUpstream(first) == null) return;
        lock (relayResolveGate)
        {
            RelayUrlCachedKey = "douyin:" + room + ":" + RelayQuality;
            RelayUrlCachedUrl = first;
            RelayUrlCachedAt = DateTime.UtcNow;
        }
        RelayLog("douyin_initial=" + (assisted ? "companion" : "native"));
    }

    private static ProcessStartInfo DouyinCompanionStart(DouyinCompanion resolver, string arguments)
    {
        var start = new ProcessStartInfo(resolver.Exe, arguments) {
            WorkingDirectory = Path.GetDirectoryName(resolver.Exe), UseShellExecute = false, CreateNoWindow = true
        };
        start.EnvironmentVariables.Remove("LIVE_HUB_CREDENTIAL_ROOT");
        return start;
    }

    private static bool PinnedDouyinResolver(Stream file, string digest)
    {
        return file.Length <= 128 * 1024 * 1024 && string.Equals(DouyinFileDigest(file), digest, StringComparison.OrdinalIgnoreCase);
    }

    // The Rust CLI starts with a visible overlay. Never show comments that
    // were hidden in C#, even when the user opted into auto-start.
    private static bool ShouldShowDouyinCompanionOverlay(string mode, DanmakuConfig config)
    {
        return mode != "off" && config.Enabled && (mode == "on" || config.AutoStart);
    }

    private static bool StartDouyinCompanionOverlay(Target target, Process player)
    {
        if (!target.DouyinViaCompanion || target.Platform != "douyin" || !Regex.IsMatch(target.Room, @"\A[0-9]{1,32}\z"))
            return false;
        var resolver = ConfiguredDouyinCompanion();
        if (resolver == null) return false;
        using (var file = File.OpenRead(resolver.Exe))
        {
            if (!PinnedDouyinResolver(file, resolver.Digest) || player.HasExited) return false;
            string args = "--data-dir " + QuoteWindowsArg(resolver.Data) + " overlay douyin:" + target.Room
                + " --player-pid " + player.Id.ToString(CultureInfo.InvariantCulture);
            using (var overlay = Process.Start(DouyinCompanionStart(resolver, args)))
            {
                if (overlay == null) return false;
                PlatformHealth.RecordForRoom("douyin", "danmaku", "companion", target.Room);
                return true;
            }
        }
    }

    // The relay writes a heartbeat every 30 seconds while media is flowing.
    // Stale, missing or reconnecting telemetry never proves the room went offline.
    internal static RoomStateKind DouyinStateFromRelay(string raw, DateTime now)
    {
        var values = ParseRelayDiag(raw);
        DateTime updated;
        if (DiagText(values, "state") != "ONLINE" || DiagLong(values, "bytes") <= 0
            || !DateTime.TryParseExact(DiagText(values, "updated"), "o", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out updated) || updated.Kind != DateTimeKind.Utc
            || updated > now || (now - updated).TotalSeconds > 45) return RoomStateKind.Unknown;
        return RoomStateKind.Live;
    }

    private static string ResolveDouyinWithCompanion(string room, string quality, out string title)
    {
        title = null;
        var resolver = ConfiguredDouyinCompanion();
        if (resolver == null) return null;
        try
        {
            string args = DouyinResolverArguments(room, quality, resolver.Data);
            if (args == null) return null;
            CurrentPlaybackCancellation.ThrowIfCancellationRequested();
            int exit;
            bool truncated;
            string output;
            using (var file = File.OpenRead(resolver.Exe))
            {
                if (!PinnedDouyinResolver(file, resolver.Digest)) return null;
                var start = DouyinCompanionStart(resolver, args);
                output = CaptureProcessOutput(start, 16000, 16384, out exit, out truncated);
            }
            if (exit != 0 || truncated) return null;
            CurrentPlaybackCancellation.ThrowIfCancellationRequested();
            string url = ParseDouyinResolverReply(output, out title);
            if (url == null || !IsSafeStreamUrl(url)) return null;
            var active = ConfiguredDouyinCompanion();
            if (active == null || active.Digest != resolver.Digest || active.Data != resolver.Data || active.Exe != resolver.Exe) return null;
            return url;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // The subprocess can see a signed live URL. Do not record its text, command or exception.
            System.Diagnostics.Debug.WriteLine("Douyin resolver unavailable: " + ex.GetType().Name);
            return null;
        }
    }
}
