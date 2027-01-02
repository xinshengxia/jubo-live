using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;

internal static partial class LiveHub
{
    // Only consider explicit, higher quality variants from the public HLS master.
    // Keep the original media URL intact, including all query parameters.
    private static List<BiliStreamCandidate> GuestBiliMaster(string body, int current, int requested)
    {
        var result = new List<BiliStreamCandidate>();
        if (string.IsNullOrEmpty(body) || body.Length > 262144) return result;
        using (var reader = new StringReader(body))
        {
            if (reader.ReadLine()?.Trim() != "#EXTM3U") return result;
            const string prefix = "#EXT-X-STREAM-INF:";
            string info = null, line;
            while ((line = reader.ReadLine()) != null && result.Count < 16)
            {
                line = line.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal))
                {
                    info = line.StartsWith(prefix, StringComparison.Ordinal) && line.Length <= 2048
                        ? line.Substring(prefix.Length) : null;
                    continue;
                }
                string attributes = info;
                info = null;
                if (attributes == null || line.Length > 4096 || Regex.IsMatch(line, @"[\s\\#]")) continue;
                var tiers = Regex.Matches(attributes, @"(?:^|,)BILI-QN=([0-9]{1,5})(?=,|$)");
                int tier;
                if (tiers.Count != 1 || !int.TryParse(tiers[0].Groups[1].Value, out tier)
                    || (tier != 400 && tier != 10000) || tier <= current || tier > requested) continue;
                var codecs = Regex.Match(attributes, "(?:^|,)CODECS=\"([^\"]+)\"").Groups[1].Value;
                string codec = codecs.Contains("avc1") ? "avc" : codecs.Contains("av01") ? "av1" : null;
                Uri url;
                if (codec == null || !Uri.TryCreate(line, UriKind.Absolute, out url)
                    || url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0
                    || !url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                    || !Regex.IsMatch(url.IdnHost, @"\.bilivideo\.(com|cn|net)\z", RegexOptions.IgnoreCase)
                    || !IsSafeRemoteHttpUrlSyntax(line)) continue;
                var qn = Regex.Matches(url.Query, @"[?&]qn=([^&]*)");
                if (qn.Count > 1 || (qn.Count == 1 && qn[0].Groups[1].Value != tier.ToString())) continue;
                result.Add(new BiliStreamCandidate { Url = line, Quality = tier, Codec = codec,
                    Source = "bili", Format = "fmp4" });
            }
        }
        return result;
    }

    private static void AddGuestBiliRoutes(Dictionary<string, object> response, string room, int requested,
        List<BiliStreamCandidate> routes)
    {
        var play = NestedDict(NestedDict(NestedDict(response, "data"), "playurl_info"), "playurl");
        var names = from stream in BiliRows(play, "stream")
                    from format in BiliRows(stream, "format")
                    from video in BiliRows(format, "codec")
                    let codec = Field(video, "codec_name")
                    where codec == "avc" || codec == "av1"
                    let path = (Field(video, "base_url") ?? "").Split('?')[0]
                    let id = Regex.Match(path, @"/([a-zA-Z0-9_-]{1,180})(?:/index\.m3u8|\.flv|\.m3u8)\z")
                    where id.Success && id.Groups[1].Value != "index"
                    orderby codec != "avc"
                    select id.Groups[1].Value;
        var found = new List<BiliStreamCandidate>();
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(CurrentPlaybackCancellation))
        {
            budget.CancelAfter(2600);
            foreach (string name in names.Distinct().Take(3))
            {
                if (budget.IsCancellationRequested) break;
                try
                {
                    string url = "https://api.live.bilibili.com/xlive/play-gateway/master/url?cid=" + room
                        + "&mid=0&pt=web&p2p_type=1&net=0&free_type=0&build=0&feature=0&qn=" + requested
                        + "&drm_type=0,1,2,3&cam_id=0&stream_name=" + name + "&try_look=1";
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.AllowAutoRedirect = false;
                    req.Proxy = null;
                    req.Timeout = req.ReadWriteTimeout = 2000;
                    req.UserAgent = "Mozilla/5.0";
                    req.Referer = "https://live.bilibili.com/";
                    var body = MetadataRequestBudget.ReadResponse(req, budget.Token, 262144);
                    found.AddRange(GuestBiliMaster(body, routes[0].Quality, requested));
                    if (found.Any(row => row.Quality == requested && row.Codec == "avc")) break;
                }
                catch (Exception ex) when (ex is WebException || ex is IOException || ex is InvalidDataException
                    || ex is PlatformResponseException || ex is TimeoutException || ex is OperationCanceledException
                    || ex is InvalidOperationException || ex is ArgumentException)
                {
                    CurrentPlaybackCancellation.ThrowIfCancellationRequested();
                }
            }
        }
        CurrentPlaybackCancellation.ThrowIfCancellationRequested();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var upgrades = found.OrderByDescending(row => row.Quality).ThenBy(row => row.Codec != "avc")
            .Where(row => seen.Add(row.Url) && IsSafeRemoteHttpUrl(row.Url)).Take(4).ToList();
        routes.InsertRange(0, upgrades);
        if (routes.Count > 8) routes.RemoveRange(8, routes.Count - 8);
    }
}
