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
using System.Web.Script.Serialization;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO.Compression;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// 从主 partial 原样搬运；仍在同一 net48 编译单元。
internal static partial class LiveHub
{
    internal static string EditorPath()
    {
        try
        {
            string notepad = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
            return File.Exists(notepad) ? notepad : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>把配置文件交给用户编辑。</summary>
    ///
    /// ⚠️ 为什么不用 `Process.Start("notepad.exe", path)`（2026-09-27 改）：
    ///    那句走 ShellExecute（默认 UseShellExecute=true），要靠**系统文件关联**找记事本 ——
    ///    .json / .txt 可能关联第三方编辑器，商店版记事本也可能经过重定向；
    ///    只要这条链断一节，Windows 就会弹出「你要如何打开这个文件？」选择框，
    ///    而那个框是**死路**：选完也改不到配置，还挡住了直播画面。
    ///    现在两步都不依赖关联：记事本用**绝对路径**直接 CreateProcess（UseShellExecute=false）；
    ///    没有记事本就退到「资源管理器里选中这个文件」，Explorer 同样不会弹选择框。
    ///    返回是否成功；失败时调用方把路径显示给用户，而不是静默什么都没发生。
    internal static bool OpenInEditor(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string editor = EditorPath();
        if (editor != null)
        {
            try
            {
                ProcessStartInfo start = new ProcessStartInfo(editor, "\"" + path + "\"");
                start.UseShellExecute = false;     // 关键：不走关联，就不会有选择框
                Process.Start(start);
                return true;
            }
            catch (Exception ex) { Diagnostics.Report("open-editor", ex); }
        }
        try
        {
            ProcessStartInfo fallback = new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"");
            fallback.UseShellExecute = false;
            Process.Start(fallback);
            return true;
        }
        catch (Exception ex) { Diagnostics.Report("open-editor-fallback", ex); }
        return false;
    }

    /// 覆盖层进程注册的「往画面上飘一行字」。非 null 就说明**本进程是弹幕覆盖层**：
    /// 内部错误只记日志 + 飘字，不弹模态框（见 ThreadException 处理器）。
    internal static Action<string> OverlayMessage;

    internal static string PlatformName(string platform)
    {
        return Platforms.Name(platform);
    }

    // 中转地址：本地回环 + 本次会话的 32 位十六进制令牌。不带令牌中转直接 403。
    // 挡的是本地无关进程误连、或用 8 条连接上限把播放挤掉；这**不是**同机恶意进程的边界
    //（会话号在命令行上可见，真要防得住得改用环境变量或继承句柄传令牌）。
    private static string RelayUrl(Target target, string port)
    {
        return "http://127.0.0.1:" + port + "/live.flv?t=" + target.SessionId;
    }

    private static bool PotChunkRequest(string requestLine)
    {
        return RelaySessionId != null && string.Equals(requestLine,
            "GET /live.flv?player=potplayer&t=" + RelaySessionId + " HTTP/1.1", StringComparison.Ordinal);
    }

    private static bool RelayRequestAllowed(string requestLine)
    {
        if (RelaySessionId == null) return true;   // 无令牌模式：旧命令行、离线测试直接调 Pump
        Match match = Regex.Match(requestLine ?? "", @"^GET /live\.flv\?(?:player=potplayer&)?t=([0-9a-fA-F]{32}) HTTP/1\.[01]$");
        return match.Success
            && string.Equals(match.Groups[1].Value, RelaySessionId, StringComparison.OrdinalIgnoreCase);
    }

    internal static void AtomicWriteAllText(string path, string content)
    {
        string directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (FileStream file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new StreamWriter(file, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                file.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
        }
    }

    private static Target Parse(string value, string selectedPlatform)
    {
        if (value == null) return null;
        string room = value.Trim();
        string platform = selectedPlatform;
        if (room.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || room.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            Uri uri;
            if (!Uri.TryCreate(room, UriKind.Absolute, out uri) || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
            string host = uri.Host.ToLowerInvariant();
            if (host == "live.bilibili.com") platform = "bili";
            else if (host == "www.huya.com" || host == "huya.com" || host == "m.huya.com") platform = "huya";
            else if (host == "www.douyu.com" || host == "douyu.com" || host == "m.douyu.com") platform = "douyu";
            else if (host == "live.douyin.com" || host == "www.douyin.com") platform = "douyin";
            else return null;
            string[] parts = uri.AbsolutePath.Trim('/').Split('/');
            room = parts[0];
            // Only URL paths have reserved site routes. Preserve explicit aliases.
            if ((platform == "huya" || platform == "douyu") && IsNonRoomPath(platform, room, parts.Length > 1)) return null;
            if (platform == "bili" && (room == "blanc" || room == "h5")) room = parts.Length > 1 ? parts[1] : "";
        }
        else
        {
            int colon = room.IndexOf(':');
            if (colon > 0)
            {
                platform = room.Substring(0, colon).Trim().ToLowerInvariant();
                room = room.Substring(colon + 1).Trim();
            }
        }
        // 房间号规则与站点根地址都来自适配器表（2026-09-27，评估报告 §7）：加平台不用再改 Parse。
        IPlatformAdapter adapter = Platforms.Get(platform);
        if (adapter == null) return null;
        if (!Regex.IsMatch(room, adapter.RoomPattern)) return null;
        return new Target { Platform = platform, Room = room, Url = adapter.BaseUrl + room };
    }

    private static bool IsNonRoomPath(string platform, string name, bool nested)
    {
        const RegexOptions comparison = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return Regex.IsMatch(name, @"^(search|video|about|download|index|activity|user|login|register)$", comparison)
            || (platform == "huya" && Regex.IsMatch(name, @"^(g|l|u)$", comparison))
            || (platform == "douyu" && nested && Regex.IsMatch(name, @"^(directory|betard|japi|lapi|wgapi)$", comparison));
    }

    // ---------------- 收藏 / 历史 ----------------

    private static List<KeyValuePair<string, string>> LoadFavorites()
    {
        return LoadFavoritesCore(false);
    }

    private sealed class FavoriteSnapshot : List<KeyValuePair<string, string>>
    {
        internal readonly List<KeyValuePair<string, string>> Original;
        internal readonly HashSet<string> ChangedRooms = new HashSet<string>();
        internal FavoriteSnapshot(IEnumerable<KeyValuePair<string, string>> entries) : base(entries)
        { Original = new List<KeyValuePair<string, string>>(this); }
    }

    private static List<KeyValuePair<string, string>> CreateFavoritesUpdate(List<KeyValuePair<string, string>> favorites)
    {
        return new FavoriteSnapshot(favorites);
    }

    private static void MarkFavoriteChanged(List<KeyValuePair<string, string>> favorites, string room)
    {
        var snapshot = favorites as FavoriteSnapshot;
        if (snapshot != null) snapshot.ChangedRooms.Add(FavoriteRoomKey(room));
    }

    private static List<KeyValuePair<string, string>> LoadFavoritesCore(bool strict)
    {
        return ReadFavoriteRows(strict, null);
    }

    // StreamReader's BOM detection can silently replace a strict decoder with a
    // permissive one. A later save would then make replacement characters permanent.
    private static string ReadLibraryJson(string path, int maxBytes, string label)
    {
        byte[] bytes;
        using (var reader = new BinaryReader(OpenLibrarySnapshot(path)))
        {
            long length = reader.BaseStream.Length;
            if (length > maxBytes) throw new InvalidDataException(label + "文件过大（" + length
                + " 字节，最多 " + maxBytes + " 字节）。");
            bytes = reader.ReadBytes((int)length);
            if (bytes.Length != length) throw new IOException(label + "文件读取不完整。");
        }
        // Preserve older BOM-marked UTF-16/32 files. UTF-32 LE must precede UTF-16 LE.
        try
        {
            foreach (Encoding encoding in new Encoding[] {
                new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
                new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
                new UTF8Encoding(true, true) })
            {
                byte[] bom = encoding.GetPreamble();
                if (bytes.Length >= bom.Length && bytes.Take(bom.Length).SequenceEqual(bom))
                    return encoding.GetString(bytes, bom.Length, bytes.Length - bom.Length);
            }
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException(label + "文件编码损坏，请检查原文件并另存为有效的 UTF-8 文本。");
        }
    }

    private static FileStream OpenLibrarySnapshot(string path)
    {
        // Opening during File.Replace can briefly see a missing or locked file.
        // Only coordinate the open. The handle keeps the old contents readable
        // while the writer publishes a new file, without blocking replacement.
        FileStream snapshot = null;
        WithDataLock(path, delegate
        {
            snapshot = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }, 250);
        return snapshot;
    }

    // An older launcher may have accepted a URL that is no longer playable.
    // Keep such records in the file without offering them as launch targets.
    private static List<KeyValuePair<string, string>> ReadFavoriteRows(bool strict,
        List<KeyValuePair<int, Dictionary<string, string>>> unsupported)
    {
        try
        {
            string json;
            // Internal limits are measured in characters, not encoded bytes.
            try { json = ReadLibraryJson(Favorites, 4 * FavoritesTransferMaxBytes + 4, "收藏"); }
            catch (FileNotFoundException) { return new FavoriteSnapshot(new List<KeyValuePair<string, string>>()); }
            catch (DirectoryNotFoundException) { return new FavoriteSnapshot(new List<KeyValuePair<string, string>>()); }
            var result = new List<KeyValuePair<string, string>>();
            var serializer = new JavaScriptSerializer { MaxJsonLength = FavoritesTransferMaxBytes };
            if (json.TrimStart().StartsWith("["))
            {
                var entries = serializer.Deserialize<List<Dictionary<string, string>>>(json);
                if (entries == null) throw new InvalidDataException("收藏文件内容为空");
                foreach (var entry in entries)
                {
                    string name, room;
                    if (entry != null && entry.TryGetValue("name", out name) && entry.TryGetValue("room", out room)
                        && !string.IsNullOrWhiteSpace(name) && Parse(room, "bili") != null)
                        result.Add(new KeyValuePair<string, string>(name, room));
                    else if (unsupported != null)
                        unsupported.Add(new KeyValuePair<int, Dictionary<string, string>>(result.Count, entry));
                }
            }
            else
            {
                // 旧文件为 {收藏名: 房间号}，读取后首次保存自动迁移成列表。
                var data = serializer.Deserialize<Dictionary<string, string>>(json);
                if (data == null) throw new InvalidDataException("收藏文件内容为空");
                foreach (var entry in data)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Key) && Parse(entry.Value, "bili") != null) result.Add(entry);
                    else if (unsupported != null)
                        unsupported.Add(new KeyValuePair<int, Dictionary<string, string>>(result.Count,
                            new Dictionary<string, string> { { "name", entry.Key }, { "room", entry.Value } }));
                }
            }
            return new FavoriteSnapshot(result);
        }
        catch (Exception ex)
        {
            if (strict) throw;
            MessageBox.Show("收藏文件无法读取：\n" + ex.Message, JuboBrand.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return new FavoriteSnapshot(new List<KeyValuePair<string, string>>());
        }
    }

    private static bool IsActiveFavoriteExportPath(string destination)
    {
        // A .json sidecar belongs to credentials only. A custom extensionless
        // favorites file and a separately exported .json file may coexist.
        var cookies = new List<string> { Cookie };
        if (!string.IsNullOrEmpty(RuntimeDir))
            foreach (var platform in PlatformLogin.All) cookies.Add(PlatformLogin.CookiesPath(platform));
        foreach (string value in cookies)
        {
            if (string.IsNullOrEmpty(value)) continue;
            string cookie = Path.GetFullPath(value);
            if (string.Equals(destination, cookie, StringComparison.OrdinalIgnoreCase)
                || string.Equals(destination, cookie + ".json", StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (string active in new[] { Favorites, RoomPreferencesPath, MultiPath, History, PathConfigFile, DanmakuHost.ConfigPath(),
            Path.Combine(DeepSeekLookupConfig.LocalDirectory, "settings.json"),
            Path.Combine(DeepSeekLookupConfig.LocalDirectory, "credential.dpapi") })
            if (!string.IsNullOrEmpty(active) && string.Equals(Path.GetFullPath(active), destination, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static int ExportFavoritesFile(string path)
    {
        string destination = Path.GetFullPath(path);
        if (IsActiveFavoriteExportPath(destination))
            throw new IOException("请选择独立的备份文件，避免覆盖应用正在使用的数据文件。");
        List<KeyValuePair<string, string>> snapshot = null;
        WithDataWriteLock(Favorites, delegate { snapshot = LoadFavoritesCore(true); });
        if (snapshot.Count == 0) throw new InvalidDataException("没有可导出的收藏。");
        AtomicWriteAllText(destination, ExportFavoritesJson(snapshot));
        return snapshot.Count;
    }

    private static void SaveFavorites(List<KeyValuePair<string, string>> favorites)
    {
        WithDataWriteLock(Favorites, delegate {
            var unsupported = new List<KeyValuePair<int, Dictionary<string, string>>>();
            var latest = ReadFavoriteRows(true, unsupported);
            var snapshot = favorites as FavoriteSnapshot;
            // Legacy files may have multiple names for the same room. Any of the
            // original names is unchanged unless the user explicitly edited it.
            var original = snapshot == null ? null : snapshot.Original.ToLookup(entry => FavoriteRoomKey(entry.Value), entry => entry.Key);
            var desired = new HashSet<string>();
            var replacements = new Dictionary<string, KeyValuePair<string, string>>();
            var additions = new List<KeyValuePair<string, string>>();
            foreach (var entry in favorites)
            {
                string key = FavoriteRoomKey(entry.Value);
                desired.Add(key);
                if (snapshot != null && !snapshot.ChangedRooms.Contains(key) && original[key].Contains(entry.Key)) continue;
                if (replacements.ContainsKey(key)) continue;
                replacements.Add(key, entry);
                additions.Add(entry);
            }
            int previousCount = latest.Count;
            // Apply renames in disk order. A partial import or edit must not
            // move existing rooms behind newly added or concurrently saved ones.
            var merged = new List<KeyValuePair<string, string>>();
            var applied = new HashSet<string>();
            foreach (var entry in latest)
            {
                string key = FavoriteRoomKey(entry.Value);
                KeyValuePair<string, string> replacement;
                if (replacements.TryGetValue(key, out replacement))
                {
                    if (applied.Add(key)) merged.Add(replacement);
                }
                else if (original == null || !original.Contains(key) || desired.Contains(key)) merged.Add(entry);
            }
            foreach (var entry in additions)
                if (!applied.Contains(FavoriteRoomKey(entry.Value))) merged.Add(entry);
            WriteFavoriteRows(merged, unsupported, previousCount, false);
            RefreshFavoriteSnapshot(favorites, merged);
        });
    }

    // The caller holds the favorites lock across the latest read, optional backup and replacement.
    private static void WriteFavoriteRows(List<KeyValuePair<string, string>> latest,
        List<KeyValuePair<int, Dictionary<string, string>>> unsupported, int previousCount, bool backup)
    {
        if (latest.Count + unsupported.Count > FavoritesTransferMaxEntries && latest.Count > previousCount)
            throw new InvalidDataException("收藏总数超过 10000 条，无法保存。");
        var data = new List<Dictionary<string, string>>();
        int pending = 0;
        for (int i = 0; i < latest.Count; i++)
        {
            while (pending < unsupported.Count && unsupported[pending].Key <= i)
                data.Add(unsupported[pending++].Value);
            var entry = latest[i];
            data.Add(new Dictionary<string, string> { { "name", entry.Key }, { "room", entry.Value } });
        }
        while (pending < unsupported.Count) data.Add(unsupported[pending++].Value);
        string payload = new JavaScriptSerializer { MaxJsonLength = FavoritesTransferMaxBytes }.Serialize(data);
        if (backup && File.Exists(Favorites))
            File.Copy(Favorites, Favorites + ".before-lookup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".bak", false);
        AtomicWriteAllText(Favorites, payload);
    }

    private static void RefreshFavoriteSnapshot(List<KeyValuePair<string, string>> favorites, List<KeyValuePair<string, string>> latest)
    {
        favorites.Clear(); favorites.AddRange(latest);
        var snapshot = favorites as FavoriteSnapshot;
        if (snapshot != null) { snapshot.Original.Clear(); snapshot.Original.AddRange(latest); snapshot.ChangedRooms.Clear(); }
    }

    private static bool InsertLookupFavorite(string name, string room, List<KeyValuePair<string, string>> favorites)
    {
        string key = FavoriteRoomKey(room);
        bool added = false;
        WithDataWriteLock(Favorites, delegate {
            var unsupported = new List<KeyValuePair<int, Dictionary<string, string>>>();
            var latest = ReadFavoriteRows(true, unsupported);
            if (!latest.Exists(entry => FavoriteRoomKey(entry.Value) == key))
            {
                int previousCount = latest.Count;
                latest.Add(new KeyValuePair<string, string>(name, room));
                WriteFavoriteRows(latest, unsupported, previousCount, true);
                added = true;
            }
            RefreshFavoriteSnapshot(favorites, latest);
        });
        return added;
    }

    private static string FavoriteRoomKey(string value)
    {
        Target target = Parse(value, "bili");
        if (target == null) throw new InvalidDataException("收藏房间无效");
        return target.Platform + ":" + target.Room;
    }

    private static void WithDataWriteLock(string path, Action write)
    {
        WithDataLock(path, write, 5000);
    }

    private static void WithDataLock(string path, Action action, int timeoutMs)
    {
        string key;
        using (SHA256 hash = SHA256.Create())
            key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()))).Replace("-", "");
        using (Mutex mutex = new Mutex(false, "Local\\LiveHub.Data." + key))
        {
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(timeoutMs); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("数据正在被另一个进程保存");
                action();
            }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
    }

    private sealed class HistorySnapshot : Dictionary<string, List<HistoryEntry>>
    {
        internal readonly HashSet<string> ChangedRooms = new HashSet<string>();
    }

    // 读取失败的快照可以记录本次播放，但不能在文件恢复可写后覆盖未读出的原历史。
    private sealed class UnreadableHistory : Dictionary<string, List<HistoryEntry>> { }
    private const string HistoryReadFailureMessage = "历史读取失败，本次启动不保存历史；请解除占用或修复文件后重启";
    private static readonly string HistoryWriterId = Guid.NewGuid().ToString("N");
    private static long historySequence;

    private static string ReadHistoryText()
    {
        try { return ReadLibraryJson(History, 4 * new JavaScriptSerializer().MaxJsonLength + 4, "历史"); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static Dictionary<string, List<HistoryEntry>> LoadHistory()
    {
        try
        {
            string json = ReadHistoryText();
            if (json != null)
            {
                var data = new JavaScriptSerializer().Deserialize<Dictionary<string, List<HistoryEntry>>>(json);
                if (data != null)
                {
                    var clean = new HistorySnapshot();
                    foreach (var pair in data)
                    {
                        if (Platforms.Get(pair.Key) == null || pair.Value == null) continue;
                        var entries = new List<HistoryEntry>();
                        var rooms = new HashSet<string>(StringComparer.Ordinal);
                        foreach (HistoryEntry entry in pair.Value)
                        {
                            if (entry == null) continue;
                            Target target = Parse(entry.Room, pair.Key);
                            if (target == null || target.Platform != pair.Key) continue;
                            entry.Room = target.Room;
                            entries.Add(entry);
                        }
                        clean[pair.Key] = entries.OrderBy(entry => entry, Comparer<HistoryEntry>.Create(CompareHistory))
                            .Where(entry => rooms.Add(entry.Room)).Take(15).ToList();
                    }
                    return clean;
                }
                throw new InvalidDataException("历史文件内容为空");
            }
        }
        catch (Exception ex) { Diagnostics.Report("历史读取", ex); return new UnreadableHistory(); }
        return new HistorySnapshot();
    }

    private static bool SaveHistory(Dictionary<string, List<HistoryEntry>> history)
    {
        if (history is UnreadableHistory) return false;
        try
        {
            WithDataWriteLock(History, delegate {
                var latest = LoadHistory();
                if (latest is UnreadableHistory) throw new IOException("无法读取最新历史，已停止保存");
                var snapshot = history as HistorySnapshot;
                foreach (var pair in history)
                    for (int i = pair.Value.Count - 1; i >= 0; i--)
                    {
                        HistoryEntry entry = pair.Value[i];
                        if (snapshot != null && !snapshot.ChangedRooms.Contains(pair.Key + ":" + entry.Room)) continue;
                        UpsertHistory(latest, pair.Key, entry);
                    }
                AtomicWriteAllText(History, new JavaScriptSerializer().Serialize(latest));
                history.Clear(); foreach (var pair in latest) history[pair.Key] = pair.Value;
                if (snapshot != null) snapshot.ChangedRooms.Clear();
            });
            return true;
        }
        catch (Exception ex) { Diagnostics.Report("历史保存", ex); return false; }
    }

    private static void AddHistory(Dictionary<string, List<HistoryEntry>> history, Target target, string name)
    {
        UpsertHistory(history, target.Platform, CreateHistoryEntry(target.Room, name, DateTime.UtcNow));
    }

    private static HistoryEntry CreateHistoryEntry(string room, string name, DateTime utcNow)
    {
        return new HistoryEntry
        {
            Room = room, Name = name, AtUtcTicks = utcNow.Ticks,
            EventId = HistoryWriterId + Interlocked.Increment(ref historySequence).ToString("D20", CultureInfo.InvariantCulture),
            At = utcNow.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
        };
    }

    private static string HistoryTimestamp(HistoryEntry entry)
    {
        return HasHistoryTimestamp(entry)
            ? new DateTime(entry.AtUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : entry.At ?? "";
    }

    private static bool HasHistoryTimestamp(HistoryEntry entry)
    {
        return entry.AtUtcTicks > 0 && entry.AtUtcTicks <= DateTime.MaxValue.Ticks;
    }

    // Legacy rows have no year or timezone. Equal legacy rows keep their read order.
    private static int CompareHistory(HistoryEntry left, HistoryEntry right)
    {
        bool leftDated = HasHistoryTimestamp(left), rightDated = HasHistoryTimestamp(right);
        if (!leftDated || !rightDated) return rightDated.CompareTo(leftDated);
        int order = right.AtUtcTicks.CompareTo(left.AtUtcTicks);
        return order != 0 ? order : string.Compare(right.EventId, left.EventId, StringComparison.Ordinal);
    }

    private static void UpsertHistory(Dictionary<string, List<HistoryEntry>> history, string platform, HistoryEntry entry)
    {
        List<HistoryEntry> list;
        if (!history.TryGetValue(platform, out list) || list == null)
        {
            list = new List<HistoryEntry>();
            history[platform] = list;
        }
        int former = list.FindIndex(item => item.Room == entry.Room);
        if (former >= 0)
        {
            if (CompareHistory(entry, list[former]) >= 0) return;
            list.RemoveAt(former);
        }
        int insert = list.FindIndex(item => CompareHistory(entry, item) < 0);
        if (insert < 0) list.Add(entry); else list.Insert(insert, entry);
        var snapshot = history as HistorySnapshot;
        if (snapshot != null) snapshot.ChangedRooms.Add(platform + ":" + entry.Room);
        while (list.Count > 15)
        {
            if (snapshot != null) snapshot.ChangedRooms.Remove(platform + ":" + list[list.Count - 1].Room);
            list.RemoveAt(list.Count - 1);
        }
    }

}
