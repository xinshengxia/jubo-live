using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class LiveHub
{
    internal const string DouyinLoginRepairMessage =
        "Windows 无法解密旧的抖音登录信息。请到「账号与登录」重新登录抖音。";

    private static bool NeedsDouyinLoginRepair()
    {
        if (SelfTestMode || string.IsNullOrEmpty(RuntimeDir)) return false;
        LoginHealth.Evidence evidence = LoginHealth.ReadLocal("douyin");
        if (!evidence.CannotDecrypt) return false;
        // An unreadable legacy mirror must not override a usable scoped login.
        return !DouyinGuard.IsLoggedIn(PlatformLogin.CookieHeaderForUri(new Uri(DouyinPagePrefix)));
    }

    private static bool IsDouyinFirstAddress(string url)
    {
        Uri uri;
        return !string.IsNullOrWhiteSpace(url) && url.Length <= 4096 && Encoding.UTF8.GetByteCount(url) <= 4096
            && !Regex.IsMatch(url, @"[\x00-\x20\x7f\\]") && Uri.TryCreate(url, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment)
            && uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.EndsWith(".douyincdn.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.EndsWith(".flv", StringComparison.OrdinalIgnoreCase) && IsSafeRemoteHttpUrlSyntax(url);
    }

    private static string ReadDouyinFirstAddress(Stream input)
    {
        string first = ReadFirstMediaAddress(input);
        return IsDouyinFirstAddress(first) ? first : null;
    }

    // Shared bounded decoding only. Each platform has its own host, format
    // and network validation before the relay can use the value.
    private static string ReadFirstMediaAddress(Stream input)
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
        try { return new UTF8Encoding(false, true).GetString(bytes, 0, length); }
        catch (DecoderFallbackException) { return null; }
    }

    private static void AcceptDouyinFirstAddress(Stream input, string room)
    {
        string first = ReadDouyinFirstAddress(input);
        if (first == null || GuardRelayUpstream(first) == null) return;
        lock (relayResolveGate)
        {
            RelayUrlCachedKey = "douyin:" + room + ":" + RelayQuality;
            RelayUrlCachedUrl = first;
            RelayUrlCachedAt = PlaybackMs();
        }
        RelayLog("douyin_initial=native");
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
}
