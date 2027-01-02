using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// 同一 Windows 桌面应用的 partial 类分片。
internal static partial class LiveHub
{
    // ---------------- 抖音 ----------------
    //
    // 取流方式（2026-09-19 实测）：房间页把房间数据内嵌在 RSC 负载里——
    //   self.__pace_f.push([1,"7:{...roomStore...streamStore...}"])</script>
    // 只要一个随机的 __ac_nonce cookie 就能拿到，**不需要 a_bogus/X-Bogus 签名、不需要登录 cookie**。
    // 加固点：
    //  1) 页面结尾有 "])</script> 和 ")]</script> 两种变体（跟请求头/灰度有关），所以不照抄任何单一正则，
    //     改为线性扫描所有 push 负载再按 JSON 解析——顺带避免正则回溯；
    //  2) 响应限时（8s，读也是 8s）+ 限量（4 MB，实测页面约 1.1 MB），不让远端把内存拉爆；
    //  3) __ac_nonce 用加密随机数生成，不用可预测的 Random；
    //  4) 解析出来的直链只接受 http/https 普通 URL，别让中转被页面内容牵着去连任意目标；
    //  5) 任何字段缺失/类型不符都返回 null，由上层给出人话错误，不抛到 UI 之外。
    private const string DouyinPagePrefix = "https://live.douyin.com/";
    private const string DouyinReferer = "https://live.douyin.com/";
    private const int DouyinMaxPageBytes = 4 * 1024 * 1024;
    private const string DouyinUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:154.0) Gecko/20100101 Firefox/154.0";

    internal sealed class DouyinRoom
    {
        public int Status;                 // 2 = 直播中
        public string RoomId;
        public string Title;
        public string Owner;
        public string OwnerId;
        public string OwnerSecUid;
        public string OwnerWebRid;
        // Room page carries the anchor avatar even when the reflow request is
        // blocked; keep it so a favorite can still show the real account image.
        public string OwnerAvatar;
        // 仅供本次弹幕握手使用，不落盘。
        public string UserUniqueId;
        public string Ttwid;
        public Dictionary<string, string> FlvUrls = new Dictionary<string, string>();
    }

    private static string DouyinNonce()
    {
        byte[] bytes = new byte[11];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        StringBuilder sb = new StringBuilder(22);
        for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString().Substring(0, 21);
    }

    // self 和 window 可以指向同一队列。只识别 push 的开头，字符串的结尾交给
    // 线性扫描器处理，避免依赖页面尾部的括号样式或改写标题等 JSON 字段。
    private static readonly Regex DouyinFlightHead = new Regex(
        @"\b(?:self|window)\.__(pace|next)_f\.push\(\[\s*([0-9]+)\s*,\s*""", RegexOptions.CultureInvariant);

    private static IEnumerable<KeyValuePair<string, string>> DouyinFlightChunks(string html)
    {
        if (string.IsNullOrEmpty(html) || html.Length > DouyinMaxPageBytes) yield break;
        var serializer = new JuboJson { MaxJsonLength = DouyinMaxPageBytes };
        for (int index = 0; index < html.Length;)
        {
            Match match = DouyinFlightHead.Match(html, index);
            if (!match.Success) yield break;
            int quote = match.Index + match.Length - 1;
            int end = FindJsonStringEnd(html, quote);
            if (end < 0) yield break;
            index = end + 1;
            string text;
            try { text = serializer.Deserialize<string>(html.Substring(quote, index - quote)); }
            catch (Exception) { continue; }
            // 仅类型 1 是可连续拼接的文本，其他类型只保留单独解析的兼容行为。
            string channel = match.Groups[2].Value == "1" ? match.Groups[1].Value : "";
            if (text != null) yield return new KeyValuePair<string, string>(channel, text);
        }
    }

    // Flight 用换行分隔记录。一次 push 可能装下多条记录，也可能只装下半条。
    // 旧页面会连续推送不带行尾的完整 JSON，继续优先尝试原始负载。
    private static IEnumerable<string> DouyinRoomPayloads(string html)
    {
        var pace = new StringBuilder();
        var next = new StringBuilder();
        foreach (var chunk in DouyinFlightChunks(html))
        {
            if (chunk.Value.Contains("roomStore")) yield return chunk.Value;
            if (chunk.Key == "pace") pace.Append(chunk.Value);
            if (chunk.Key == "next") next.Append(chunk.Value);
        }
        foreach (var channel in new[] { pace, next })
            using (var reader = new StringReader(channel.ToString()))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                    if (line.Contains("roomStore")) yield return line;
            }
    }

    private static int FindJsonStringEnd(string text, int quote)
    {
        for (int i = quote + 1; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\') { i++; continue; }
            if (c == '"') return i;
        }
        return -1;
    }

    private static Dictionary<string, object> NestedDict(Dictionary<string, object> data, string name)
    {
        if (data == null) return null;
        object value;
        return data.TryGetValue(name, out value) ? value as Dictionary<string, object> : null;
    }

    private static string DouyinAvatar(Dictionary<string, object> anchor)
    {
        var thumb = NestedDict(anchor, "avatar_thumb");
        object raw;
        if (thumb == null || !thumb.TryGetValue("url_list", out raw)) return null;
        foreach (object value in AsArray(raw) ?? new object[0])
        {
            string url = LookupAvatarCache.Normalize(value as string);
            if (LookupAvatarCache.Allowed(url)) return url;
        }
        return null;
    }

    private static IEnumerable<Dictionary<string, object>> DouyinRoomEntries(string html)
    {
        var serializer = new JuboJson { MaxJsonLength = DouyinMaxPageBytes };
        foreach (string payload in DouyinRoomPayloads(html))
        {
            string json = Regex.Replace(payload, @"^\w+:", "");      // 去掉 flight 前缀，如 "7:"
            object parsed;
            try { parsed = serializer.DeserializeObject(json); }
            catch (Exception) { continue; }
            // 负载形态实测有两种：[{...}] 或单个 {...}，都要吃。
            // 注意不能直接用 AsArray：Dictionary 也实现 IEnumerable，会被拆成 KeyValuePair。
            var single = parsed as Dictionary<string, object>;
            object[] items = single != null ? new object[] { single } : AsArray(parsed);
            if (items == null) continue;
            foreach (object item in items)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null) continue;
                var info = NestedDict(NestedDict(NestedDict(entry, "state"), "roomStore"), "roomInfo");
                if (info != null) yield return info;
            }
        }
    }

    internal static DouyinRoom ParseDouyinRoom(string html)
    {
        foreach (var entry in DouyinRoomEntries(html))
        {
            var room = NestedDict(entry, "room");
            if (room == null) continue;
            var info = new DouyinRoom();
            int status;
            info.Status = int.TryParse(Field(room, "status"), out status) ? status : 0;
            info.RoomId = Field(room, "id_str");
            info.Title = Field(room, "title");
            // Offline pages can put the anchor beside the room, with no room.owner.
            var roomOwner = NestedDict(room, "owner");
            var roomAnchor = NestedDict(room, "anchor");
            var pageAnchor = NestedDict(entry, "anchor");
            var owner = roomOwner ?? roomAnchor ?? pageAnchor;
            info.Owner = Field(owner, "nickname");
            info.OwnerId = Field(owner, "id_str") ?? Field(owner, "id");
            info.OwnerSecUid = Field(owner, "sec_uid");
            info.OwnerWebRid = Field(owner, "web_rid");
            info.OwnerAvatar = DouyinAvatar(roomOwner) ?? DouyinAvatar(roomAnchor) ?? DouyinAvatar(pageAnchor);
            var flv = NestedDict(NestedDict(room, "stream_url"), "flv_pull_url");
            if (flv != null)
                foreach (var pair in flv)
                    if (pair.Value != null) info.FlvUrls[pair.Key.ToUpperInvariant()] = pair.Value.ToString();
            return info;
        }
        return null;
    }

    // 抖音在风控/限流时会返回「空壳页」：RSC 框架和 roomStore 都在，但 roomStore.roomInfo 里没有 room
    // （和「房间不存在」页同模板）。ParseDouyinRoom 对这两种情况都只能返回 null ——
    // 这里单独判一次「是不是空壳页」，好把「临时限流」和「页面改版」区分开（2026-10-26 新增）。
    internal static bool DouyinPageMissingRoom(string html)
    {
        bool shell = false;
        foreach (var info in DouyinRoomEntries(html))
        {
            if (NestedDict(info, "room") != null) return false;
            shell = true;
        }
        return shell;
    }

    // 画质优先级：FULL_HD1（原画）→ HD1 → SD1 → SD2
    private static string PickDouyinFlvUrl(Dictionary<string, string> urls)
    {
        return PickDouyinFlvUrlForQuality(urls, "best");
    }

    private static string PickDouyinFlvUrlForQuality(Dictionary<string, string> urls, string quality)
    {
        if (urls == null) return null;
        string[] order = NormalizeQuality(quality) == "smooth"
            ? new[] { "SD1", "SD2", "HD1", "FULL_HD1" }
            : NormalizeQuality(quality) == "high"
                ? new[] { "HD1", "SD1", "SD2", "FULL_HD1" }
                : new[] { "FULL_HD1", "HD1", "SD1", "SD2" };
        foreach (string name in order)
        {
            string value;
            if (urls.TryGetValue(name, out value) && IsSafeStreamUrl(value)) return value;
        }
        return null;
    }

}
