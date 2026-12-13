using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static partial class LiveHub
{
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
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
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
        var candidates = new List<BiliStreamCandidate>();
        if (Field(root, "code") != "0") return candidates;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var play = NestedDict(NestedDict(NestedDict(root, "data"), "playurl_info"), "playurl");
        foreach (string preferred in flvOnly ? new[] { "flv" } : new[] { "flv", "fmp4", "ts" })
        foreach (string codecName in new[] { "avc", "hevc" })
        foreach (var stream in BiliRows(play, "stream"))
        foreach (var format in BiliRows(stream, "format"))
        {
            if (Field(format, "format_name") != preferred) continue;
            foreach (var codec in BiliRows(format, "codec"))
            {
                string path = Field(codec, "base_url");
                if (Field(codec, "codec_name") != codecName || string.IsNullOrEmpty(path) || !path.StartsWith("/")) continue;
                int quality;
                int.TryParse(Field(codec, "current_qn"), out quality);
                foreach (var route in BiliRows(codec, "url_info"))
                {
                    Uri host;
                    if (!Uri.TryCreate(Field(route, "host"), UriKind.Absolute, out host) || host.AbsolutePath != "/") continue;
                    string url = host.GetLeftPart(UriPartial.Authority) + path + Field(route, "extra");
                    if (IsSafeRemoteHttpUrl(url) && seen.Add(url))
                    {
                        candidates.Add(new BiliStreamCandidate {
                            Url = url, Format = preferred, Codec = codecName, Quality = quality, Source = "bili"
                        });
                        if (candidates.Count == 8) return candidates;
                    }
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

    internal static List<BiliStreamCandidate> TryBiliPlaybackCandidates(string room, string quality, string cookieFile, bool flvOnly = false)
    {
        var unavailable = new List<BiliStreamCandidate>();
        if (!Regex.IsMatch(room ?? "", @"\A[0-9]{1,20}\z")) return unavailable;
        try
        {
            var cookies = CredentialCookies.FilterByPlatform(CredentialCookies.Load(cookieFile), "bili");
            var init = BiliPlaybackJson("room/v1/Room/room_init?id=" + room, cookies);
            var data = NestedDict(init, "data");
            string canonical = Field(data, "room_id"), state = Field(data, "live_status");
            if (Field(init, "code") != "0" || (state != "1" && state != "2") || !Regex.IsMatch(canonical ?? "", @"\A[0-9]{1,20}\z")) return unavailable;
            int qn = quality == "smooth" ? 250 : quality == "high" ? 400 : 10000;
            List<BiliStreamCandidate> candidates = BiliPlaybackCandidates(
                BiliPlaybackJson("xlive/web-room/v2/index/getRoomPlayInfo?room_id=" + canonical
                + "&protocol=0,1&format=0,1,2&codec=0,1&platform=web&ptype=8&qn=" + qn, cookies), flvOnly);
            foreach (var candidate in candidates) candidate.CanonicalRoom = canonical;
            var exact = candidates.FindAll(delegate(BiliStreamCandidate candidate) { return candidate.Quality == qn; });
            exact.AddRange(candidates.FindAll(delegate(BiliStreamCandidate candidate) { return candidate.Quality != qn; }));
            return exact;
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
