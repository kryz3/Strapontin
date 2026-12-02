using System.Text.RegularExpressions;

namespace Strapontin.Core;

public sealed record ParsedName(bool IsEpisode, string Title, int? Year, int? Season, int? Episode, string? Quality);

/// Devine titre, année, saison/épisode et qualité à partir d'un nom de release
/// (« Film.2019.1080p.BluRay.x265-GRP.mkv », « Série/Saison 1/Série.S01E02.mkv »).
public static class FilenameParser
{
    public static readonly HashSet<string> VideoExtensions =
    [
        "mkv", "mp4", "m4v", "avi", "mov", "ts", "m2ts", "webm", "wmv", "mpg", "mpeg", "flv", "ogv",
    ];

    internal static readonly HashSet<string> JunkTags =
    [
        "2160p", "1080p", "1080i", "720p", "576p", "480p", "4k", "uhd", "bluray", "blu-ray", "bdrip", "brrip",
        "remux", "web-dl", "webdl", "webrip", "web", "hdtv", "dvdrip", "hdrip", "hdlight", "x264", "x265",
        "h264", "h265", "h 264", "h 265", "hevc", "avc", "av1", "xvid", "10bit", "10-bit", "8bit", "hdr", "hdr10",
        "hdr10plus", "dv", "dolby vision", "dts", "dts-hd", "truehd", "atmos", "ac3", "eac3", "ddp5", "dd5", "aac",
        "flac", "multi", "multi-vf2", "vf2", "vff", "vfq", "vfi", "vf", "vo", "vostfr", "french", "truefrench",
        "subfrench", "english", "proper", "repack", "extended", "unrated", "remastered", "imax", "complete",
        "integrale", "intégrale", "custom", "fansub", "amzn", "nf", "dsnp", "hmax", "atvp",
    ];

    // Chemins lus avec « / » comme avec « \ », quelle que soit la plateforme : les règles ne dépendent pas de l'OS
    // (et les tests sous Linux couvrent les chemins Windows).
    static readonly char[] Seps = ['/', '\\'];
    static string FileName(string path) { var i = path.LastIndexOfAny(Seps); return i < 0 ? path : path[(i + 1)..]; }
    static string? DirName(string path)
    {
        var t = path.TrimEnd(Seps);
        var i = t.LastIndexOfAny(Seps);
        return i <= 0 ? null : t[..i];
    }
    static string Stem(string path) { var n = FileName(path); var d = n.LastIndexOf('.'); return d <= 0 ? n : n[..d]; }
    static string Ext(string path) { var n = FileName(path); var d = n.LastIndexOf('.'); return d <= 0 ? "" : n[(d + 1)..].ToLowerInvariant(); }

    public static bool IsVideo(string path, long? size = null)
    {
        var name = FileName(path);
        if (!VideoExtensions.Contains(Ext(path)) || name.StartsWith('.')) return false;
        var stem = Stem(path).ToLowerInvariant();
        var isSample = Regex.IsMatch(stem, @"(^|[\W_])(sample|trailer|bande[ ._-]?annonce)([\W_]|$)");
        if (isSample && (size ?? 0) < 300L * 1024 * 1024) return false;
        return true;
    }

    public static ParsedName Parse(string path, string? root = null)
    {
        var stem = Stem(path);
        var quality = QualityString(stem);
        var name = Normalize(stem);

        // 1) épisode : S01E02, 1x02
        var m = FirstMatch(@"(?i)\bs(\d{1,2})\s?e(\d{1,4})(?!\d)", name) ?? FirstMatch(@"(?i)\b(\d{1,2})x(\d{2,3})\b", name);
        if (m != null)
        {
            var title = Clean(name[..m.Index]);
            if (title.Length == 0) title = ShowNameFromFolders(path, root) ?? stem;
            var (t, y) = SplitYear(title);
            return new ParsedName(true, t, y, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), quality);
        }
        // 2) dossier « Saison 2 » + fichier « E03 » / « Episode 3 » / « 03 »
        if (SeasonFromFolder(path) is { } season &&
            FirstMatch(@"(?i)(?:^|\s)(?:e|ep|episode|épisode)?\s?(\d{1,3})(?:\s|$)", name) is { } m2)
        {
            var show = ShowNameFromFolders(path, root) ?? Clean(name[..m2.Index]);
            var (t, y) = SplitYear(show);
            return new ParsedName(true, t.Length == 0 ? stem : t, y, season, int.Parse(m2.Groups[1].Value), quality);
        }
        // 3) film : titre avant la dernière année plausible, sinon avant le premier tag technique
        var (t3, y3) = SplitYear(name);
        var title3 = t3;
        if (y3 == null) title3 = CutAtJunk(name);
        title3 = Clean(title3);
        if (title3.Length == 0) title3 = Clean(stem);
        return new ParsedName(false, title3, y3, null, null, quality);
    }

    // Aides

    internal static Match? FirstMatch(string pattern, string s)
    {
        var m = Regex.Match(s, pattern);
        return m.Success ? m : null;
    }

    /// Points et underscores -> espaces, crochets de groupe retirés.
    internal static string Normalize(string s)
    {
        var o = Regex.Replace(s, @"^\[[^\]]*\]\s*", "");
        o = Regex.Replace(o, @"[._]", " ");
        return Regex.Replace(o, @"\s+", " ");
    }

    internal static string Clean(string s)
    {
        var t = Regex.Replace(s, @"[\(\[\{]\s*$", "");
        t = Regex.Replace(t, @"[\s\-–:,(\[]+$", "");
        t = Regex.Replace(t, @"^[\s\-–]+", "");
        return t.Trim();
    }

    /// Coupe à la dernière année (1900-2099) qui n'est pas en tout début de nom.
    internal static (string, int?) SplitYear(string s)
    {
        var ms = Regex.Matches(s, @"(?<![\d])(19\d{2}|20\d{2})(?![\d])");
        for (var i = ms.Count - 1; i >= 0; i--)
        {
            var m = ms[i];
            var before = Clean(s[..m.Index]);
            if (before.Length == 0) continue;   // « 1917 » ou « 2001 l'odyssée » : c'est le titre
            return (Clean(CutAtJunk(before)), int.Parse(m.Value));
        }
        return (Clean(s), null);
    }

    internal static string CutAtJunk(string s)
    {
        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            var lw = w.ToLowerInvariant().Trim('(', ')', '[', ']', '-');
            var bas = lw.Split('-')[0];
            if (i > 0 && (JunkTags.Contains(lw) || JunkTags.Contains(bas))) break;
            kept.Add(w);
        }
        return string.Join(' ', kept);
    }

    static string ParentName(string path) => FileName(DirName(path) ?? "");

    internal static int? SeasonFromFolder(string path)
    {
        var parent = ParentName(path).Trim();
        var m = FirstMatch(@"(?i)^(?:saison|season|s)\s?(\d{1,2})$", parent);
        return m == null ? null : int.Parse(m.Groups[1].Value);
    }

    static string Std(string p) => p.Replace('\\', '/').TrimEnd('/');

    internal static string? ShowNameFromFolders(string path, string? root)
    {
        var dir = DirName(path);
        for (var i = 0; i < 2 && !string.IsNullOrEmpty(dir); i++)
        {
            if (root != null && string.Equals(Std(dir), Std(root), StringComparison.OrdinalIgnoreCase)) return null;
            var n = FileName(dir.TrimEnd(Seps));
            if (SeasonFromFolder(dir + "/x") == null && !string.IsNullOrEmpty(n))
            {
                var cleaned = Clean(CutAtJunk(Regex.Replace(Normalize(n), @"(?i)\s(saison|season|s)\s?\d{1,2}.*$", "")));
                if (cleaned.Length > 0) return cleaned;
            }
            dir = DirName(dir);
        }
        return null;
    }

    public static string? QualityString(string s)
    {
        var l = s.ToLowerInvariant();
        var q = new List<string>();
        bool Has(string p) => Regex.IsMatch(l, p);
        if (Has(@"2160p|\b4k\b|\buhd\b")) q.Add("4K");
        else if (Has("1080[pi]")) q.Add("1080p");
        else if (Has("720p")) q.Add("720p");
        if (Has("remux")) q.Add("Remux");
        else if (Has(@"blu-?ray|bdrip|brrip")) q.Add("Blu-ray");
        else if (Has(@"web-?dl|webrip|\bweb\b")) q.Add("WEB");
        if (Has(@"\bdv\b|dolby.?vision|\bdovi\b")) q.Add("Dolby Vision");
        if (Has(@"hdr10\+|hdr10plus")) q.Add("HDR10+"); else if (Has(@"\bhdr(10)?\b")) q.Add("HDR");
        if (Has(@"x265|h\.?265|hevc")) q.Add("HEVC");
        else if (Has(@"x264|h\.?264|avc")) q.Add("H.264");
        else if (Has(@"\bav1\b")) q.Add("AV1");
        if (Has("atmos")) q.Add("Atmos");
        if (Has("truehd")) q.Add("TrueHD");
        else if (Has(@"dts-?hd|dts-?ma")) q.Add("DTS-HD");
        else if (Has(@"\bdts\b")) q.Add("DTS");
        return q.Count == 0 ? null : string.Join(" · ", q);
    }
}
