using System;
using System.Collections.Generic;

internal sealed class EmoticonDictionary
{
    private const int MaxCodeLength = 64;
    private const int MaxEntries = 2048;
    internal const int MaxMirrors = 4;
    private readonly object _gate = new object();
    private readonly Dictionary<string, string[]> _byCode =
        new Dictionary<string, string[]>(StringComparer.Ordinal);
    private readonly HashSet<string> _unknownCodes = new HashSet<string>(StringComparer.Ordinal);

    public int UnknownCodeCount { get { lock (_gate) { return _unknownCodes.Count; } } }
    public int Count { get { lock (_gate) { return _byCode.Count; } } }

    public string[] UnknownCodes
    {
        get
        {
            lock (_gate)
            {
                string[] list = new string[_unknownCodes.Count];
                _unknownCodes.CopyTo(list);
                return list;
            }
        }
    }

    internal static bool IsOpening(char c) { return c == '[' || c == '［'; }
    private static bool IsClosing(char c) { return c == ']' || c == '］'; }

    private static string NormalizeCode(string code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        code = code.Trim();
        if (code.Length == 0 || code.Length > MaxCodeLength + 2) return null;
        if (IsOpening(code[0]) && IsClosing(code[code.Length - 1]) && code.Length > 1)
            code = code.Substring(1, code.Length - 2);
        code = code.Trim();
        if (code.Length == 0 || code.Length > MaxCodeLength) return null;
        foreach (char c in code)
            if (IsOpening(c) || IsClosing(c) || char.IsControl(c)) return null;
        return "[" + code + "]";
    }

    public void Add(string code, string url) { AddUrls(code, new string[] { url }); }

    public void AddUrls(string code, IEnumerable<string> urls)
    {
        code = NormalizeCode(code);
        if (code == null) return;
        List<string> approved = new List<string>();
        foreach (string candidate in urls)
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 2048) continue;
            string url = candidate.Trim();
            if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
            if (!LiveHub.IsSafeRemoteHttpUrlSyntax(url) || approved.Contains(url)) continue;
            approved.Add(url);
            if (approved.Count == MaxMirrors) break;
        }
        if (approved.Count == 0) return;
        lock (_gate)
        {
            if (_byCode.Count >= MaxEntries && !_byCode.ContainsKey(code)) return;
            _byCode[code] = approved.ToArray();
            _unknownCodes.Remove(code);
        }
    }

    public bool TryGet(string code, out string url)
    {
        url = null;
        code = NormalizeCode(code);
        if (code == null) return false;
        lock (_gate)
        {
            string[] urls;
            if (!_byCode.TryGetValue(code, out urls)) return false;
            url = urls[0];
            return true;
        }
    }

    public bool TryMatchAt(string text, int start, out string url, out int end)
    {
        string[] urls;
        bool matched = TryMatchImagesAt(text, start, out urls, out end);
        url = matched ? urls[0] : null;
        return matched;
    }

    internal bool TryMatchImagesAt(string text, int start, out string[] urls, out int end)
    {
        urls = null;
        end = start;
        if (text == null || start < 0 || start >= text.Length || !IsOpening(text[start])) return false;
        int limit = Math.Min(text.Length, start + MaxCodeLength + 2);
        for (int close = start + 1; close < limit; close++)
        {
            if (IsOpening(text[close])) return false;
            if (!IsClosing(text[close])) continue;
            string code = NormalizeCode(text.Substring(start, close - start + 1));
            if (code == null) return false;
            lock (_gate)
            {
                if (!_byCode.TryGetValue(code, out urls))
                {
                    if (_byCode.Count > 0 && _unknownCodes.Count < 200) _unknownCodes.Add(code);
                    return false;
                }
            }
            end = close + 1;
            return true;
        }
        return false;
    }

    public void Clear() { lock (_gate) { _byCode.Clear(); _unknownCodes.Clear(); } }
}
