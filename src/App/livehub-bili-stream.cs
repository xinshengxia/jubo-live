using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

internal static partial class LiveHub
{
    // The native response is already available when the launcher chooses
    // between FLV and HLS. Reuse only a known FLV CDN for that fresh relay.
    // Unknown CDN families still go through normal resolution in the child.
    private static bool IsBiliFirstAddress(string url)
    {
        Uri uri;
        return !string.IsNullOrEmpty(url) && url.Length <= 4096
            && System.Text.Encoding.UTF8.GetByteCount(url) <= 4096
            && !Regex.IsMatch(url, @"[\x00-\x20\x7f\\]") && Uri.TryCreate(url, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment)
            && uri.HostNameType == UriHostNameType.Dns
            && (uri.IdnHost.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.EndsWith(".bilivideo.net", StringComparison.OrdinalIgnoreCase))
            && uri.AbsolutePath.EndsWith(".flv", StringComparison.OrdinalIgnoreCase)
            && IsSafeRemoteHttpUrlSyntax(url);
    }

    private static void AcceptBiliFirstAddress(Stream input, string room)
    {
        string first = ReadFirstMediaAddress(input);
        if (!IsBiliFirstAddress(first) || GuardRelayUpstream(first) == null) return;
        lock (relayResolveGate)
        {
            RelayUrlCachedKey = "bili:" + room + ":" + RelayQuality;
            RelayUrlCachedUrl = first;
            RelayUrlCachedAt = PlaybackMs();
        }
        RelayLog("bili_initial=native");
    }

    // Match the login check and danmaku client. A structured mirror can
    // outlive a replaced or removed Netscape file and belong to another user.
    private static List<CookieRecord> BiliPlaybackCookies(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string text = PlatformCredentialStorage.ReadText(path);
                if (text.Length <= 2 * 1024 * 1024)
                    return CredentialCookies.FilterByPlatform(CredentialCookies.ParseNetscape(text), "bili");
            }
        }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
        return new List<CookieRecord>();
    }

    // Bilibili's room_init and getRoomPlayInfo endpoints, also used by jubo-live-rust.
    private static Dictionary<string, object> BiliPlaybackJson(string endpoint, List<CookieRecord> cookies)
    {
        var uri = new Uri("https://api.live.bilibili.com/" + endpoint);
        var request = (HttpWebRequest)WebRequest.Create(uri);
        request.AllowAutoRedirect = false;
        request.Proxy = null;
        request.Timeout = request.ReadWriteTimeout = 5000;
        request.UserAgent = "Mozilla/5.0";
        request.Referer = "https://live.bilibili.com/";
        request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        var header = CredentialCookies.HeaderForUri(cookies, uri);
        if (!string.IsNullOrEmpty(header)) request.Headers["Cookie"] = header;
        string json = MetadataRequestBudget.ReadResponse(request, CurrentPlaybackCancellation, MetadataRequestBudget.JsonBytes);
        return new JuboJson().Deserialize<Dictionary<string, object>>(json);
    }

    private static IEnumerable<Dictionary<string, object>> BiliRows(Dictionary<string, object> parent, string key)
    {
        object raw;
        if (parent == null || !parent.TryGetValue(key, out raw)) yield break;
        foreach (object value in AsArray(raw) ?? new object[0])
        {
            var item = value as Dictionary<string, object>;
            if (item != null) yield return item;
        }
    }

    internal sealed class BiliStreamCandidate
    {
        public string Url { get; set; }
        internal string CanonicalRoom;
        public string Format { get; set; }
        public string Codec { get; set; }
        public int Quality { get; set; }
        public string Source { get; set; }
    }

    internal static List<BiliStreamCandidate> BiliPlaybackCandidates(Dictionary<string, object> root, bool flvOnly)
    {
        return BiliCandidatesForQuality(root, flvOnly, 0);
    }

    private static int BiliTier(Dictionary<string, object> codec)
    {
        int tier;
        return int.TryParse(Field(codec, "current_qn"), out tier) && tier > 0 ? tier : 0;
    }

    private static long BiliFallbackOrder(int tier, int requested)
    {
        if (tier == 0) return long.MaxValue;
        return tier <= requested ? -tier : tier;
    }

    private static List<BiliStreamCandidate> BiliCandidatesForQuality(Dictionary<string, object> root, bool flvOnly, int requestedQn)
    {
        var candidates = new List<BiliStreamCandidate>();
        if (Field(root, "code") != "0") return candidates;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var play = NestedDict(NestedDict(NestedDict(root, "data"), "playurl_info"), "playurl");
        // 先排档位，再占用八条线路。直连 AVC 可以跨格式降档，避免多条原画
        // CDN 挤掉更合适的分片流。精确命中和 HEVC 兜底仍保留原格式偏好。
        string[] formats = flvOnly ? new[] { "flv" } : new[] { "flv", "fmp4", "ts" };
        var codecs = from stream in BiliRows(play, "stream")
                     from format in BiliRows(stream, "format")
                     let formatIndex = Array.IndexOf(formats, Field(format, "format_name"))
                     where formatIndex >= 0
                     from codec in BiliRows(format, "codec")
                     let name = Field(codec, "codec_name")
                     where name == "avc" || name == "hevc"
                        || (name == "av1" && formats[formatIndex] == "fmp4"
                            && (Field(codec, "base_url") ?? "").Split('?')[0].EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                     let tier = BiliTier(codec)
                     let fallback = requestedQn > 0 && tier != requestedQn
                     let hevcBackup = fallback && name == "hevc"
                     orderby fallback, hevcBackup, hevcBackup ? formatIndex : 0,
                         fallback ? BiliFallbackOrder(tier, requestedQn) : 0L,
                         formatIndex, name == "av1", name == "hevc"
                     select new { Row = codec, Format = formats[formatIndex], Name = name, Tier = tier };
        foreach (var codec in codecs)
        {
            string path = Field(codec.Row, "base_url");
            if (string.IsNullOrEmpty(path)
                || !path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
                || path.Length == 1 || path[1] == '?' || path.Contains("#")) continue;
            foreach (var route in BiliRows(codec.Row, "url_info"))
            {
                Uri host;
                if (!Uri.TryCreate(Field(route, "host"), UriKind.Absolute, out host) || host.AbsolutePath != "/"
                    || host.Query.Length != 0 || host.Fragment.Length != 0 || host.UserInfo.Length != 0) continue;
                string url = host.GetLeftPart(UriPartial.Authority) + path + Field(route, "extra");
                if (IsSafeRemoteHttpUrl(url) && seen.Add(url))
                {
                    candidates.Add(new BiliStreamCandidate {
                        Url = url, Format = codec.Format, Codec = codec.Name, Quality = codec.Tier, Source = "bili"
                    });
                    if (candidates.Count == 8) return candidates;
                }
            }
        }
        return candidates;
    }

    internal static string BiliPlaybackUrl(Dictionary<string, object> root, bool flvOnly)
    {
        List<BiliStreamCandidate> candidates = BiliPlaybackCandidates(root, flvOnly);
        return candidates.Count == 0 ? null : candidates[0].Url;
    }

    internal static string TryBiliPlaybackUrl(string room, string quality, string cookieFile, bool flvOnly = false)
    {
        List<BiliStreamCandidate> candidates = TryBiliPlaybackCandidates(room, quality, cookieFile, flvOnly);
        return candidates.Count == 0 ? null : candidates[0].Url;
    }

    // getRoomPlayInfo 已经包含所有传输格式。仅在允许直连的启动阶段回退，
    // 中转重连仍只接收 FLV，不能把分片播放列表交给 FLV 解析器。
    private static List<BiliStreamCandidate> BiliPlaybackRoutes(Dictionary<string, object> play, bool flvOnly,
        int qn, bool allowHlsFallback)
    {
        var candidates = BiliCandidatesForQuality(play, flvOnly, qn);
        if (flvOnly && allowHlsFallback && (candidates.Count == 0 || candidates[0].Quality < qn))
        {
            // Only at startup can the player switch to HLS. Never feed a playlist to the relay.
            var direct = BiliCandidatesForQuality(play, false, qn);
            if (candidates.Count == 0 || (direct.Count > 0 && direct[0].Quality <= qn
                && direct[0].Quality > candidates[0].Quality)) return direct;
        }
        return candidates;
    }

    internal static List<BiliStreamCandidate> TryBiliPlaybackCandidates(string room, string quality, string cookieFile,
        bool flvOnly = false, bool allowHlsFallback = false)
    {
        var unavailable = new List<BiliStreamCandidate>();
        if (!Regex.IsMatch(room ?? "", @"\A[0-9]{1,20}\z")) return unavailable;
        try
        {
            var cookies = BiliPlaybackCookies(cookieFile);
            var init = BiliPlaybackJson("room/v1/Room/room_init?id=" + room, cookies);
            var data = NestedDict(init, "data");
            string canonical = Field(data, "room_id"), state = Field(data, "live_status");
            if (Field(init, "code") != "0" || (state != "1" && state != "2") || !Regex.IsMatch(canonical ?? "", @"\A[0-9]{1,20}\z")) return unavailable;
            int qn = quality == "smooth" ? 250 : quality == "high" ? 400 : 10000;
            var play = BiliPlaybackJson("xlive/web-room/v2/index/getRoomPlayInfo?room_id=" + canonical
                + "&protocol=0,1&format=0,1,2&codec=0,1,2&platform=web&ptype=8&qn=" + qn, cookies);
            var candidates = BiliPlaybackRoutes(play, flvOnly, qn, allowHlsFallback);
            if (state == "1" && (!flvOnly || allowHlsFallback) && qn >= 400
                && candidates.Count != 0 && candidates[0].Quality < qn
                && !cookies.Any(row => row.Name == "SESSDATA" && !string.IsNullOrEmpty(row.Value)))
                AddGuestBiliRoutes(play, canonical, qn, candidates);
            foreach (var candidate in candidates) candidate.CanonicalRoom = canonical;
            return candidates;
        }
        catch (WebException) { CurrentPlaybackCancellation.ThrowIfCancellationRequested(); return unavailable; }
        catch (InvalidDataException) { return unavailable; }
        catch (PlatformResponseException) { return unavailable; }
        catch (TimeoutException) { return unavailable; }
        catch (IOException) { CurrentPlaybackCancellation.ThrowIfCancellationRequested(); return unavailable; }
        catch (ArgumentException) { return unavailable; }
        catch (InvalidOperationException) { return unavailable; }
    }
}
