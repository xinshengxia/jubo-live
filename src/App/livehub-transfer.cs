using System;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using FavoriteList = System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>;

internal static partial class LiveHub
{
    private const string TransferFormat = "jubo-live-transfer";
    [Flags] private enum TransferScope { None = 0, Groups = 1, Reminders = 2, Playback = 4, History = 8, Preferences = 7 }
    private sealed class TransferPlan
    {
        internal FavoriteList Before, After;
        internal int Added, Updated, Same, Duplicate, Invalid, LegacyQuality;
        internal Dictionary<string, RoomPreferences> Patches = new Dictionary<string, RoomPreferences>();
        internal string PreviousProfiles;
        internal IList HistoryRows = new object[0];
        internal List<string> ChangedNames = new List<string>();
        internal string Summary()
        {
            return string.Format("新增 {0} · 覆盖 {1} · 相同 {2} · 重复 {3} · 无效 {4}", Added, Updated, Same, Duplicate, Invalid);
        }
    }

    private static JavaScriptSerializer TransferCodec()
    { return new JavaScriptSerializer { MaxJsonLength = FavoritesTransferMaxBytes, RecursionLimit = 16 }; }

    // Do not copy settings wholesale: devices, local programs and credentials
    // have no representation in this allowlist.
    private static Dictionary<string, object> PortableOptions(RoomPreferences room, TransferScope scope)
    {
        var result = new Dictionary<string, object>();
        foreach (var item in room.Encode())
        {
            TransferScope field;
            switch (item.Key)
            {
                case "group": case "starred": field = TransferScope.Groups; break;
                case "notify": field = TransferScope.Reminders; break;
                case "player": case "quality": case "buffer": case "danmaku": case "scMode": case "enhancement":
                    field = TransferScope.Playback; break;
                default: continue;
            }
            if ((scope & field) != 0) result.Add(item.Key, item.Value);
        }
        return result;
    }

    private static string EncodeTransfer(FavoriteList favorites, Dictionary<string, RoomPreferences> profiles, TransferScope scope)
    {
        var rows = new List<Dictionary<string, string>>();
        var rooms = new Dictionary<string, object>(StringComparer.Ordinal);
        var codec = TransferCodec();
        // Use the existing exporter for validation and canonical platform prefixes.
        var entries = codec.Deserialize<List<Dictionary<string, string>>>(ExportFavoritesJson(favorites));
        foreach (var row in entries)
        {
            rows.Add(row);
            RoomPreferences room;
            if (!profiles.TryGetValue(row["room"], out room)) continue;
            var fields = PortableOptions(room, scope);
            if (fields.Count > 0) rooms[row["room"]] = fields;
        }
        string json = codec.Serialize(new { format = TransferFormat, version = 1, favorites = rows, rooms = rooms }) + "\n";
        if (Encoding.UTF8.GetByteCount(json) > FavoritesTransferMaxBytes) throw new InvalidDataException("迁移文件超过 16 MiB。");
        return json;
    }

    private static int ExportTransfer(string path, TransferScope scope)
    {
        if (scope == TransferScope.None) return ExportFavoritesFile(path);
        string destination = Path.GetFullPath(path);
        if (IsActiveFavoriteExportPath(destination)) throw new IOException("请选择独立的迁移文件，避免覆盖本地数据。");
        string json = null;
        int count = 0;
        WithDataWriteLock(Favorites, delegate {
            WithDataWriteLock(RoomPreferencesPath, delegate {
                var current = LoadFavoritesCore(true);
                count = current.Count;
                if (count == 0) throw new InvalidDataException("没有可迁移的收藏。");
                json = EncodeTransfer(current, ReadRoomPreferences(RoomPreferencesPath), scope);
            });
        });
        AtomicWriteAllText(destination, json);
        return count;
    }

    private static string ReadTransferProfiles()
    {
        if (!File.Exists(RoomPreferencesPath)) return null;
        LocalData.RequireOrdinaryPath(RoomPreferencesPath);
        return ReadLibraryJson(RoomPreferencesPath, RoomPreferencesLimit, "房间设置");
    }

    private static TransferPlan PreviewTransfer(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > FavoritesTransferMaxBytes)
            throw new InvalidDataException("请选择非空且不超过 16 MiB 的 JSON。");
        var plan = new TransferPlan();
        var codec = TransferCodec();
        var document = codec.DeserializeObject(json);
        var map = document as Dictionary<string, object>;
        var rows = document as IList;
        bool bundle = map != null && map.ContainsKey("format") && object.Equals(map["format"], TransferFormat);
        Dictionary<string, object> rooms = null;
        if (bundle)
        {
            if (map.Count != 4 || !map.ContainsKey("version") || !object.Equals(map["version"], 1)
                || !map.ContainsKey("favorites") || !map.ContainsKey("rooms"))
                throw new InvalidDataException("无法识别迁移版本或字段。请更新聚播后重试。");
            rows = map["favorites"] as IList;
            rooms = map["rooms"] as Dictionary<string, object>;
            if (rooms == null || rows == null || rooms.Count > FavoritesTransferMaxEntries || rows.Count > FavoritesTransferMaxEntries)
                throw InvalidRoomPreferences();
            foreach (var item in rows)
            {
                var row = item as Dictionary<string, object>;
                if (row == null || row.Count != 2 || !row.ContainsKey("name") || !row.ContainsKey("room") || !(row["room"] is string)
                    || FavoriteRoomKey((string)row["room"]) != (string)row["room"]) throw new InvalidDataException("迁移文件中的房间无效。");
            }
        }
        else if (map != null && (map.Any(v => (v.Key == "history" || v.Key == "favorites") && !(v.Value is string))))
        {
            if (map.Keys.Any(k => k != "favorites" && k != "history")) throw new InvalidDataException("请选择导出文件，不要选择程序配置。");
            if (map.ContainsKey("history"))
            {
                plan.HistoryRows = map["history"] as IList;
                if (plan.HistoryRows == null) throw new InvalidDataException("无法识别此历史文件。请选择导出的收藏。");
            }
            if (map.ContainsKey("favorites")) rows = map["favorites"] as IList;
        }
        if (!bundle && rows != null)
        {
            foreach (object item in rows)
            {
                var row = item as IDictionary<string, object>;
                if (row == null || !row.ContainsKey("target")) continue;
                var target = row["target"] as IDictionary<string, object>;
                if (target != null && target.ContainsKey("quality") && !string.Equals(target["quality"] as string, "best", StringComparison.OrdinalIgnoreCase))
                    plan.LegacyQuality++;
            }
        }
        int total;
        var entries = ParseFavoritesImport(json, out plan.Invalid, out total);
        if (total > FavoritesTransferMaxEntries || (bundle && plan.Invalid > 0)) throw new InvalidDataException("迁移文件含无效收藏或超过 10000 条。");
        if (entries.Count == 0 && plan.HistoryRows.Count == 0) throw new InvalidDataException("没有可导入的收藏。");
        var incoming = new Dictionary<string, KeyValuePair<string, string>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var item in entries)
        {
            string key = FavoriteRoomKey(item.Value);
            if (incoming.ContainsKey(key)) plan.Duplicate++; else order.Add(key);
            incoming[key] = item;
        }
        if (rooms != null)
        {
            foreach (var item in rooms)
            {
                var patch = item.Value as Dictionary<string, object>;
                if (patch == null || !incoming.ContainsKey(item.Key) || patch.ContainsKey("device")
                    || patch.Values.Any(value => value == null)) throw InvalidRoomPreferences();
                plan.Patches.Add(item.Key, RoomPreferences.Decode(patch));
            }
        }
        WithDataWriteLock(Favorites, delegate {
            plan.Before = LoadFavoritesCore(true);
            if (plan.Patches.Count != 0) WithDataWriteLock(RoomPreferencesPath, delegate {
                plan.PreviousProfiles = ReadTransferProfiles();
                ReadRoomPreferences(RoomPreferencesPath);
            });
        });
        var old = plan.Before.GroupBy(f => FavoriteRoomKey(f.Value)).ToDictionary(g => g.Key, g => g.First().Key);
        var changes = new FavoriteList();
        foreach (var key in order)
        {
            var item = incoming[key];
            string previous;
            if (!old.TryGetValue(key, out previous)) plan.Added++;
            else if (previous == item.Key) { plan.Same++; continue; }
            else {
                plan.Updated++;
                plan.ChangedNames.Add(key + " · " + previous + " → " + item.Key);
            }
            changes.Add(item);
        }
        if (plan.Before.Count + plan.Added > FavoritesTransferMaxEntries) throw new InvalidDataException("合并后收藏超过 10000 条。");
        plan.After = changes.Count == 0 ? CreateFavoritesUpdate(plan.Before) :
            ImportFavoritesText(ExportFavoritesJson(changes), plan.Before).Favorites;
        return plan;
    }

    private static Dictionary<string, List<HistoryEntry>> PrepareTransferHistory(IList inputs)
    {
        if (inputs.Count > FavoritesTransferMaxEntries) throw new InvalidDataException("播放历史数量过大。");
        var current = LoadHistory();
        if (current is UnreadableHistory) throw new IOException("历史无法读取，未进行导入。");
        foreach (object item in inputs)
        {
            var row = item as Dictionary<string, object>;
            string name = null;
            Target target = null;
            if (row != null && row.ContainsKey("target") && row.ContainsKey("name"))
            {
                target = ParseFavoritesJsonTarget(row["target"]);
                name = row["name"] as string;
            }
            string display;
            if (target == null || name == null || !ValidFavoriteName(name, out display))
                throw new InvalidDataException("历史格式不兼容。可取消选择历史后重试。");
            List<HistoryEntry> existing;
            if (current.TryGetValue(target.Platform, out existing) &&
                (existing.Count >= 15 || existing.Any(h => h.Room == target.Room))) continue;
            var entry = new HistoryEntry { Room = target.Room, Name = display, At = "" };
            object stamp;
            DateTimeOffset utc;
            if (row.TryGetValue("played_at", out stamp) && stamp != null)
            {
                if (!DateTimeOffset.TryParse(stamp as string, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out utc))
                    throw new InvalidDataException("历史时间格式不兼容，未进行导入。");
                entry.AtUtcTicks = utc.UtcDateTime.Ticks;
                entry.At = HistoryTimestamp(entry);
            }
            else if (row.TryGetValue("legacy_time", out stamp) && stamp is string)
            {
                string text = (string)stamp;
                if (text.Length > 128 || text.Any(char.IsControl)) throw new InvalidDataException("历史时间无效。");
                entry.At = text;
            }
            UpsertHistory(current, target.Platform, entry);
        }
        return current;
    }

    private static string SerializeProfiles(Dictionary<string, RoomPreferences> rows)
    {
        if (rows.Count > FavoritesTransferMaxEntries) throw new InvalidDataException("房间设置数量已达上限。");
        var codec = new JavaScriptSerializer { MaxJsonLength = RoomPreferencesLimit, RecursionLimit = 8 };
        string json = codec.Serialize(new Dictionary<string, object> {
            { "version", 1 }, { "rooms", rows.ToDictionary(pair => pair.Key, pair => pair.Value.Encode()) }
        });
        if (Encoding.UTF8.GetByteCount(json) > RoomPreferencesLimit) throw new InvalidDataException("房间设置文件过大。");
        return json;
    }

    // Recheck under the normal lock order. Each file is atomic; an interrupted
    // bundle is safe to apply again and unchanged favorites are not rewritten.
    private static void CommitTransfer(TransferPlan plan, TransferScope scope)
    {
        bool withHistory = (scope & TransferScope.History) != 0 && plan.HistoryRows.Count != 0;
        bool withRooms = (scope & TransferScope.Preferences) != 0 && plan.Patches.Count != 0;
        if (plan.Same + plan.Added + plan.Updated == 0 && !withHistory)
            throw new InvalidDataException("该文件仅含历史，请单独选择导入播放历史。");
        WithDataWriteLock(Favorites, delegate {
            if (!plan.Before.SequenceEqual(LoadFavoritesCore(true)))
                throw new InvalidOperationException("收藏已发生变化，请重新打开文件核对预览。");
            Action commit = delegate {
                string profilesJson = null;
                if (withRooms)
                {
                    if (plan.PreviousProfiles != ReadTransferProfiles())
                        throw new InvalidOperationException("房间偏好已发生变化，请重新打开文件核对预览。");
                    var rooms = ReadRoomPreferences(RoomPreferencesPath);
                    var old = SerializeProfiles(rooms);
                    foreach (var pair in plan.Patches)
                    {
                        RoomPreferences profile;
                        if (!rooms.TryGetValue(pair.Key, out profile)) profile = new RoomPreferences();
                        var fields = profile.Encode();
                        foreach (var field in PortableOptions(pair.Value, scope)) fields[field.Key] = field.Value;
                        var updated = RoomPreferences.Decode(fields);
                        if (!updated.IsEmpty) rooms[pair.Key] = updated;
                    }
                    profilesJson = SerializeProfiles(rooms);
                    if (profilesJson == old) profilesJson = null;
                }
                var history = withHistory ? PrepareTransferHistory(plan.HistoryRows) : null;
                string historyJson = history == null ? null : new JavaScriptSerializer().Serialize(history);
                bool changed = plan.Added + plan.Updated != 0;
                string oldFavorites = changed && File.Exists(Favorites) ? ReadLibraryJson(Favorites, 4 * FavoritesTransferMaxBytes + 4, "收藏") : null;
                if (changed) SaveFavorites(plan.After);
                bool wroteProfiles = false;
                try
                {
                    if (profilesJson != null) { AtomicWriteAllText(RoomPreferencesPath, profilesJson); wroteProfiles = true; }
                    if (historyJson != null) AtomicWriteAllText(History, historyJson);
                }
                catch (Exception failed)
                {
                    try
                    {
                        if (wroteProfiles)
                        {
                            if (plan.PreviousProfiles != null) AtomicWriteAllText(RoomPreferencesPath, plan.PreviousProfiles);
                            else File.Delete(RoomPreferencesPath);
                        }
                        if (changed)
                        {
                            if (oldFavorites != null) AtomicWriteAllText(Favorites, oldFavorites);
                            else File.Delete(Favorites);
                        }
                    }
                    catch (Exception recovery) { throw new IOException("部分项目未完成，保留迁移文件，重新预览后再导入。", new AggregateException(failed, recovery)); }
                    throw;
                }
            };
            Action locked = delegate { if (withHistory) WithDataWriteLock(History, commit); else commit(); };
            if (withRooms) WithDataWriteLock(RoomPreferencesPath, locked); else locked();
        });
    }
}
