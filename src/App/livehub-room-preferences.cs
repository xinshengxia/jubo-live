using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static partial class LiveHub
{
    // A local sidecar keeps the existing favorites interchange format free of
    // group names, notification choices and machine-specific audio endpoints.
    private static string RoomPreferencesPath
    {
        get { return string.IsNullOrEmpty(Favorites) ? null : Favorites + ".rooms.json"; }
    }

    private sealed class RoomPreferences
    {
        internal bool Starred, Notify;
        internal string Group = "", Player = "", Quality = "", Buffer = "", Danmaku = "", ScMode = "", Enhancement = "", Device = "";

        internal bool OverridesPlayback
        {
            get { return Player != "" || Quality != "" || Buffer != "" || Danmaku != "" || ScMode != "" || Enhancement != "" || Device != ""; }
        }

        internal bool IsEmpty
        {
            get { return !Starred && !Notify && Group == "" && !OverridesPlayback; }
        }

        internal string Summary()
        {
            var items = new List<string>();
            if (Player != "") items.Add(Player == "mpv" ? "mpv" : "PotPlayer");
            if (Quality != "") items.Add(Quality == "best" ? "原画优先" : Quality == "high" ? "高清优先" : "流畅优先");
            if (Danmaku != "") items.Add(Danmaku == "auto" ? "弹幕随总开关" : Danmaku == "on" ? "弹幕开" : "弹幕关");
            if (ScMode != "" && Danmaku != "off") items.Add(ScMode == "full" ? "SC 完整" :
                ScMode == "compact" ? "SC 紧凑" : ScMode == "badge" ? "SC 角标" : "SC 关");
            if (Buffer != "") items.Add(Buffer == "follow" ? "mpv 跟紧直播" : Buffer == "low" ? "mpv 低延迟" : "mpv 更稳定");
            if (Enhancement != "") items.Add(Enhancement == "off" ? "无增强" : Enhancement == "light"
                ? "轻度增强" : Enhancement == "high" ? "高质量增强" : "多开省资源");
            if (Device != "") items.Add("指定 mpv 音频设备");
            return string.Join(" · ", items);
        }

        // Empty strings mean inherit. Persist only explicit choices, never a
        // snapshot of today's global defaults or a transient playback state.
        internal Dictionary<string, object> Encode()
        {
            var row = new Dictionary<string, object>();
            if (Starred) row.Add("starred", true);
            if (Notify) row.Add("notify", true);
            if (Group != "") row.Add("group", Group);
            if (Player != "") row.Add("player", Player);
            if (Quality != "") row.Add("quality", Quality);
            if (Buffer != "") row.Add("buffer", Buffer);
            if (Danmaku != "") row.Add("danmaku", Danmaku);
            if (ScMode != "") row.Add("scMode", ScMode);
            if (Enhancement != "") row.Add("enhancement", Enhancement);
            if (Device != "") row.Add("device", Device);
            return row;
        }

        internal static RoomPreferences Decode(Dictionary<string, object> row)
        {
            var options = new RoomPreferences();
            if (row == null) throw InvalidRoomPreferences();
            foreach (var entry in row)
            {
                string value = entry.Value as string;
                if (entry.Key == "starred" && entry.Value is bool) options.Starred = (bool)entry.Value;
                else if (entry.Key == "notify" && entry.Value is bool) options.Notify = (bool)entry.Value;
                else if (entry.Key == "group" && ValidGroup(value)) options.Group = value;
                else if (entry.Key == "player" && (value == "mpv" || value == "potplayer")) options.Player = value;
                else if (entry.Key == "quality" && (value == "best" || value == "high" || value == "smooth")) options.Quality = value;
                else if (entry.Key == "buffer" && (value == "low" || value == "stable" || value == "follow")) options.Buffer = value;
                else if (entry.Key == "danmaku" && (value == "on" || value == "off" || value == "auto")) options.Danmaku = value;
                else if (entry.Key == "scMode" && ValidRoomScMode(value)) options.ScMode = value;
                else if (entry.Key == "enhancement" && (value == "high" || value == "light" || value == "off" || value == "economical")) options.Enhancement = value;
                else if (entry.Key == "device" && IsRoomDevice(value)) options.Device = value;
                else throw InvalidRoomPreferences();
            }
            return options;
        }

        internal static bool ValidGroup(string group)
        {
            if (string.IsNullOrEmpty(group) || group.Length > 48 || group.Trim() != group) return false;
            int letters = 0;
            for (int i = 0; i < group.Length; i++)
            {
                if (++letters > 24 || char.IsControl(group[i])) return false;
                if (char.IsSurrogatePair(group, i)) i++;
                else if (char.IsSurrogate(group[i])) return false;
            }
            return true;
        }

        // Compare against the dialog's original snapshot under the file lock.
        // Concurrent edits to other rooms or other options survive a save.
        internal static RoomPreferences Merge(RoomPreferences before, RoomPreferences edited, RoomPreferences current)
        {
            var origin = before.Encode();
            var desired = edited.Encode();
            var merged = current.Encode();
            foreach (string field in origin.Keys.Union(desired.Keys))
            {
                object oldValue, value, latest;
                origin.TryGetValue(field, out oldValue);
                desired.TryGetValue(field, out value);
                if (object.Equals(oldValue, value)) continue;
                merged.TryGetValue(field, out latest);
                if (!object.Equals(oldValue, latest) && !object.Equals(value, latest))
                    throw new InvalidOperationException("另一个窗口已更改同一项。请重新打开房间设置后再保存。");
                if (value == null) merged.Remove(field);
                else merged[field] = value;
            }
            return Decode(merged);
        }

        internal string Apply(Target target, string player, bool explicitPlayer)
        {
            if (!explicitPlayer && Player != "") player = Player;
            if (Quality != "") target.Quality = Quality;
            if (Buffer != "") target.BufferMode = Buffer;
            if (Danmaku != "") target.DanmakuMode = Danmaku;
            if (ScMode != "") target.RoomScMode = ScMode;
            if (Enhancement != "")
            {
                target.Economical = Enhancement == "economical";
                target.MpvEnhancement = target.Economical ? null : Enhancement;
            }
            if (Device != "") target.MpvOutputDevice = Device;
            return player;
        }
    }

    internal static bool ValidRoomScMode(string mode)
    {
        return mode == "full" || mode == "compact" || mode == "badge" || mode == "off";
    }

    // The overlay is a separate child for each playback. Keep the older
    // positional demo/screenshot parameters intact. Only send known values.
    private static string RoomOverlayMode(Target target)
    {
        bool force = target.DanmakuMode == "on";
        string style = ValidRoomScMode(target.RoomScMode) ? target.RoomScMode : "inherit";
        return !force && style == "inherit" ? "overlay" : (force ? "overlay:on:" : "overlay:auto:") + style;
    }

    private static InvalidDataException InvalidRoomPreferences()
    {
        return new InvalidDataException("房间设置格式无效或版本不兼容，已保留原文件。");
    }

    private const int RoomPreferencesLimit = 8 * 1024 * 1024;
    private static Dictionary<string, RoomPreferences> ReadRoomPreferences(string path)
    {
        var rows = new Dictionary<string, RoomPreferences>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(path)) return rows;
        string json;
        try { json = ReadLibraryJson(path, RoomPreferencesLimit, "房间设置"); }
        catch (FileNotFoundException) { return rows; }
        catch (DirectoryNotFoundException) { return rows; }
        var codec = new JavaScriptSerializer { MaxJsonLength = RoomPreferencesLimit, RecursionLimit = 8 };
        var root = codec.DeserializeObject(json) as Dictionary<string, object>;
        object version, data;
        if (root == null || root.Count != 2 || !root.TryGetValue("version", out version) || !object.Equals(version, 1)
            || !root.TryGetValue("rooms", out data)) throw InvalidRoomPreferences();
        var rooms = data as Dictionary<string, object>;
        if (rooms == null || rooms.Count > FavoritesTransferMaxEntries) throw InvalidRoomPreferences();
        foreach (var entry in rooms)
        {
            if (entry.Key.Length > 256 || FavoriteRoomKey(entry.Key) != entry.Key) throw InvalidRoomPreferences();
            rows.Add(entry.Key, RoomPreferences.Decode(entry.Value as Dictionary<string, object>));
        }
        return rows;
    }

    private static Dictionary<string, RoomPreferences> SaveRoomSelection(
        Target target, string name, string path, RoomPreferences original, RoomPreferences edited)
    {
        Dictionary<string, RoomPreferences> result = null;
        WithDataWriteLock(Favorites, delegate
        {
            if (FavoriteName(target, LoadFavoritesCore(true)) != name)
                throw new InvalidOperationException("收藏已变更，请重新选择房间。");
            result = WriteRoomPreferences(path, WorkbenchAvatarService.Key(target), original, edited);
        });
        return result;
    }

    private static Dictionary<string, RoomPreferences> WriteRoomPreferences(
        string path, string key, RoomPreferences original, RoomPreferences edited)
    {
        if (string.IsNullOrEmpty(path) || key == null || key.Length > 256 || FavoriteRoomKey(key) != key)
            throw InvalidRoomPreferences();
        Dictionary<string, RoomPreferences> result = null;
        WithDataWriteLock(path, delegate
        {
            result = ReadRoomPreferences(path);
            RoomPreferences current;
            if (!result.TryGetValue(key, out current)) current = new RoomPreferences();
            var next = RoomPreferences.Merge(original, edited, current);
            if (next.IsEmpty) result.Remove(key);
            else result[key] = next;
            if (result.Count > FavoritesTransferMaxEntries) throw new InvalidDataException("房间设置数量已达上限。");
            var codec = new JavaScriptSerializer { MaxJsonLength = RoomPreferencesLimit, RecursionLimit = 8 };
            string json = codec.Serialize(new Dictionary<string, object> {
                { "version", 1 }, { "rooms", result.ToDictionary(pair => pair.Key, pair => pair.Value.Encode()) }
            });
            if (System.Text.Encoding.UTF8.GetByteCount(json) > RoomPreferencesLimit)
                throw new InvalidDataException("房间设置文件过大，无法保存。");
            AtomicWriteAllText(path, json);
        });
        return result;
    }

    private static bool IsRoomDevice(string device)
    {
        Guid id;
        return device != null && device.Length == 45 && device.StartsWith("wasapi/", StringComparison.Ordinal)
            && Guid.TryParseExact(device.Substring(7), "B", out id);
    }

    // Only the machine-local device ID can enter a launch argument. Display
    // names come from the configured player's list and never become options.
    private static Dictionary<string, string> ParseRoomDevices(string help)
    {
        var devices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in (help ?? "").Split('\n'))
        {
            Match match = Regex.Match(line.Trim(), @"^'(wasapi/[^']+)'\s+\((.+)\)$");
            string key = match.Groups[1].Value;
            if (!match.Success || !IsRoomDevice(key) || devices.ContainsKey(key)) continue;
            string name = match.Groups[2].Value.Trim();
            if (name.Length > 0 && name.Length <= 256 && !name.Any(char.IsControl)) devices.Add(key, name);
        }
        return devices;
    }

    private static Dictionary<string, string> ListRoomDevices(string executable)
    {
        int exit;
        bool truncated;
        var probe = new System.Diagnostics.ProcessStartInfo(executable, "--no-config --load-scripts=no --ao=wasapi --audio-device=help");
        string help = CaptureProcessOutput(probe, 4000, 65536, out exit, out truncated, measureAfterStart: true);
        if (exit != 0 || truncated) throw new IOException("未能取得 mpv 音频设备列表。");
        return ParseRoomDevices(help);
    }

    private static void CheckRoomDevice(Target target, string executable)
    {
        if (string.IsNullOrEmpty(target.MpvOutputDevice)) return;
        try
        {
            if (IsRoomDevice(target.MpvOutputDevice) && ListRoomDevices(executable).ContainsKey(target.MpvOutputDevice))
                return;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) { Diagnostics.Report("读取音频设备", error); }
        target.MpvOutputDevice = null;
        target.MpvDeviceUnavailable = true;
    }
}
