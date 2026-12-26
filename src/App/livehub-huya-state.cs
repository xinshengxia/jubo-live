using System.Text.RegularExpressions;

internal enum HuyaLiveState { Unknown, Live, Offline, Replay }

// 启动器与弹幕客户端共用。未识别/请求失败必须是 Unknown，不能误报下播。
internal static class HuyaRoomState
{
    internal static HuyaLiveState ParseApiStatus(string status)
    {
        switch ((status ?? "").Trim().ToUpperInvariant())
        {
            case "ON": return HuyaLiveState.Live;
            case "OFF": return HuyaLiveState.Offline;
            case "REPLAY": return HuyaLiveState.Replay;
            default: return HuyaLiveState.Unknown;
        }
    }

    internal static HuyaLiveState FromRoomState(RoomStateKind state)
    {
        if (state == RoomStateKind.Live) return HuyaLiveState.Live;
        if (state == RoomStateKind.Offline) return HuyaLiveState.Offline;
        if (state == RoomStateKind.Replay) return HuyaLiveState.Replay;
        return HuyaLiveState.Unknown;
    }

    // Ignore templates in comments, scripts and styles. Only a complete class
    // token on an element can confirm that playback should wait for a restart.
    private static readonly Regex RoomClass = new Regex(
        @"<!--.*?(?:-->|\z)|<(?:script|style)\b.*?(?:</(?:script|style)\s*>|\z)"
        + @"|<[a-z][a-z0-9:-]*\b[^<>]*?\sclass\s*=\s*(?:""([^""]*)""|'([^']*)')",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    internal static HuyaLiveState Parse(string html)
    {
        foreach (Match match in RoomClass.Matches(html ?? ""))
        {
            string classes = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            foreach (string name in classes.Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries))
            {
                switch (name.ToLowerInvariant())
                {
                    case "livestatus-on": return HuyaLiveState.Live;
                    case "livestatus-off": return HuyaLiveState.Offline;
                    case "livestatus-replay": return HuyaLiveState.Replay;
                }
            }
        }
        return HuyaLiveState.Unknown;
    }

    internal static string Suffix(HuyaLiveState state)
    {
        if (state == HuyaLiveState.Offline) return "（未开播）";
        if (state == HuyaLiveState.Replay) return "（回放中）";
        return "";
    }
}
