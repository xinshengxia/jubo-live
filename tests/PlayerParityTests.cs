using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

internal static partial class HardeningTests
{
    private static void TestPlayerParity()
    {
        Type renderer = hub.Assembly.GetType("DanmakuRenderer", true);
        var counts = new Dictionary<string, int>();
        string fixture = Path.Combine(SourceRoot, "tests", "fixtures", "player-parity.txt");
        foreach (string entry in File.ReadAllLines(fixture))
        {
            if (entry.Length == 0 || entry.StartsWith("#")) continue;
            string[] v = entry.Split('|');
            string result;
            switch (v[0])
            {
                case "room":
                    object target = Call("Parse", v[1], "bili");
                    result = target == null ? "reject" : LookupGet(target, "Platform") + ":" + LookupGet(target, "Room");
                    break;
                case "quality":
                    var formats = new List<Dictionary<string, object>>();
                    foreach (string level in v[2].Split(','))
                    {
                        var row = BiliFixtureFormat("flv", "https://cdn.bilivideo.com");
                        var codec = ((Dictionary<string, object>[])row["codec"])[0];
                        codec["current_qn"] = int.Parse(level);
                        codec["base_url"] = "/" + level + "-" + formats.Count + ".flv";
                        formats.Add(row);
                    }
                    var stream = new Dictionary<string, object> { { "format", formats.ToArray() } };
                    var data = new Dictionary<string, object> { { "stream", new[] { stream } } };
                    foreach (string field in new[] { "playurl", "playurl_info", "data" })
                        data = new Dictionary<string, object> { { field, data } };
                    data["code"] = 0;
                    var choices = (IList)Call("BiliCandidatesForQuality", data, true, int.Parse(v[1]));
                    result = LookupGet(choices[0], "Quality").ToString();
                    break;
                case "progress":
                    object gate = LookupNew("PotProgressGate");
                    bool confirmed = false;
                    foreach (string row in v[1].Split(';'))
                    {
                        string[] f = row.Split(',');
                        confirmed = (bool)LookupCall(gate, "Observe", long.Parse(f[0]), int.Parse(f[1]),
                            long.Parse(f[2]), long.Parse(f[3]));
                    }
                    result = confirmed ? "1" : "0";
                    break;
                case "capacity":
                    result = LookupCall(renderer, "AdaptiveChatCapacity", int.Parse(v[1]), int.Parse(v[2]),
                        double.Parse(v[3], CultureInfo.InvariantCulture)).ToString();
                    break;
                case "delay":
                    result = LookupCall(renderer, "FineDelay", int.Parse(v[1]), int.Parse(v[2])).ToString();
                    break;
                default:
                    throw new InvalidDataException("未知用例 " + entry);
            }
            Check(result == v[v.Length - 1], "跨版样例 " + entry + " 实际 " + result);
            if (!counts.ContainsKey(v[0])) counts.Add(v[0], 0);
            counts[v[0]]++;
        }
        Check(counts["room"] >= 10 && counts["quality"] >= 5 && counts["progress"] >= 9
            && counts["capacity"] >= 5 && counts["delay"] >= 4, "跨版样例覆盖五类行为");
    }
}
