using System.Globalization;
using System.Text;
using System.Xml;

namespace Strapontin.Core;

/// Ce qu'est une entrée de playlist : une chaîne en direct, un film ou un épisode de série à la demande.
public enum IPTVKind { Live, Movie, Series }

/// Une entrée de playlist M3U (#EXTINF + adresse).
public sealed record IPTVEntry
{
    /// Stable d'une mise à jour de la playlist à l'autre : tvg-id s'il existe, sinon groupe + nom.
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    public string? TvgId { get; init; }
    public string? Logo { get; init; }
    public string Group { get; init; } = "";
    public int? Number { get; init; }
    public IPTVKind Kind { get; init; }
    /// Playlist d'origine.
    public string Playlist { get; init; } = "";
    /// Pays (voir `IPTVCountry`).
    public string? Country { get; init; }
}

/// Lecture rapide d'une playlist M3U / M3U8 étendue (dizaines de milliers d'entrées : une seule passe, pas de regex).
public static class M3UParser
{
    public sealed record Result(List<IPTVEntry> Entries, string? GuideUrl);

    public static Result Parse(string text, string playlist = "")
    {
        var entries = new List<IPTVEntry>(text.Length / 120);
        string? guide = null;
        (Dictionary<string, string> Attrs, string Title)? pending = null;
        string? groupOverride = null;
        var seen = new Dictionary<string, int>();
        var autoNumber = 0;
        var expl = new HashSet<string>();

        using var reader = new StringReader(text);
        string? raw;
        while ((raw = reader.ReadLine()) != null)
        {
            var line = raw.Trim(' ', '\t', '﻿');
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTM3U"))
            {
                var a = Attributes(line);
                guide = a.GetValueOrDefault("url-tvg") ?? a.GetValueOrDefault("x-tvg-url") ?? guide;
            }
            else if (line.StartsWith("#EXTINF"))
            {
                pending = Extinf(line);
                groupOverride = null;
            }
            else if (line.StartsWith("#EXTGRP:")) groupOverride = line[8..].Trim();
            else if (line.StartsWith('#')) continue;   // #EXTVLCOPT et autres : ignorés
            else if (pending is { } p)
            {
                var a = p.Attrs;
                var name = (p.Title.Length == 0 ? a.GetValueOrDefault("tvg-name") : p.Title) ?? line;
                var group = a.GetValueOrDefault("group-title") ?? groupOverride ?? "Autres";
                var kind = Classify(line, group, a);
                if (kind == IPTVKind.Live) autoNumber++;
                int? number = int.TryParse(a.GetValueOrDefault("tvg-chno"), out var n1) ? n1
                    : int.TryParse(a.GetValueOrDefault("channel-number"), out var n2) ? n2
                    : kind == IPTVKind.Live ? autoNumber : null;
                var tvgId = a.GetValueOrDefault("tvg-id");
                var id = (string.IsNullOrEmpty(tvgId) ? $"{group}|{name}" : tvgId).ToLowerInvariant();
                // même tvg-id pour plusieurs entrées (qualités, sources de secours) : identifiants distincts
                if (seen.TryGetValue(id, out var c)) { seen[id] = c + 1; id += $"#{c + 1}"; } else seen[id] = 1;
                if (a.ContainsKey("tvg-chno") || a.ContainsKey("channel-number")) expl.Add(playlist + "/" + id);
                entries.Add(new IPTVEntry
                {
                    Id = playlist + "/" + id, Name = name, Url = line, TvgId = tvgId,
                    Logo = a.GetValueOrDefault("tvg-logo") is { Length: > 0 } logo ? logo : null, Group = group,
                    Number = number, Kind = kind, Playlist = playlist,
                    Country = IPTVCountry.Detect(a.GetValueOrDefault("tvg-country"), group, name, tvgId),
                });
                pending = null;
            }
        }
        // numéros : ceux de la playlist s'il y en a ; sinon l'ordre des chaînes (1, 2, 3…)
        if (entries.Any(e => e.Kind == IPTVKind.Live && e.Number != null && expl.Contains(e.Id)))
            for (var i = 0; i < entries.Count; i++)
                if (!expl.Contains(entries[i].Id)) entries[i] = entries[i] with { Number = null };
        return new Result(entries, guide);
    }

    /// `#EXTINF:-1 tvg-id="x" group-title="Sport",Nom` → (attributs, nom). Les virgules dans les attributs entre
    /// guillemets ne coupent pas le nom.
    internal static (Dictionary<string, string>, string) Extinf(string line)
    {
        var inQuote = false;
        var comma = -1;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"') inQuote = !inQuote;
            else if (c == ',' && !inQuote) { comma = i; break; }
        }
        if (comma < 0) return (Attributes(line), "");
        return (Attributes(line[..comma]), line[(comma + 1)..].Trim());
    }

    /// `clé="valeur"` (ou `clé=valeur`), clés en minuscules.
    internal static Dictionary<string, string> Attributes(string s)
    {
        var outp = new Dictionary<string, string>();
        var i = 0;
        while (i < s.Length)
        {
            // nom de l'attribut : lettres, chiffres, tirets
            var j = i;
            while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '-' || s[j] == '_')) j++;
            if (j > i && j < s.Length && s[j] == '=')
            {
                var key = s[i..j].ToLowerInvariant();
                var k = j + 1;
                string value;
                if (k < s.Length && s[k] == '"')
                {
                    k++;
                    var start = k;
                    while (k < s.Length && s[k] != '"') k++;
                    value = s[start..Math.Min(k, s.Length)];
                    k++;
                }
                else
                {
                    var start = k;
                    while (k < s.Length && s[k] != ' ') k++;
                    value = s[start..k];
                }
                outp[key] = value;
                i = k;
            }
            else i = Math.Max(j, i + 1);
        }
        return outp;
    }

    /// Direct, film ou série : l'adresse d'abord (Xtream : /movie/, /series/ ; fichiers .mp4, .mkv…), puis le groupe.
    internal static IPTVKind Classify(string url, string group, Dictionary<string, string> attrs)
    {
        var u = url.ToLowerInvariant();
        if (u.Contains("/series/")) return IPTVKind.Series;
        if (u.Contains("/movie/")) return IPTVKind.Movie;
        var path = u.Split('?')[0];
        string[] vodExt = [".mp4", ".mkv", ".avi", ".mov", ".m4v", ".wmv"];
        var g = CatalogFold.Fold(group);
        string[] seriesWords = ["serie", "series", "tv show", "shows", "saison"];
        bool SeriesLike() => seriesWords.Any(g.Contains) || IsEpisodeName(attrs.GetValueOrDefault("tvg-name") ?? "");
        if (vodExt.Any(path.EndsWith)) return SeriesLike() ? IPTVKind.Series : IPTVKind.Movie;
        // flux en direct évident : liste HLS, transport MPEG-TS, chemin /live/ — quel que soit le nom du groupe
        if (path.EndsWith(".m3u8") || path.EndsWith(".ts") || u.Contains("/live/")) return IPTVKind.Live;
        // adresse sans extension : seuls les groupes marqués VOD sont du catalogue
        if (g.Contains("vod") && !g.Contains("live")) return SeriesLike() ? IPTVKind.Series : IPTVKind.Movie;
        return IPTVKind.Live;
    }

    internal static bool IsEpisodeName(string s) => System.Text.RegularExpressions.Regex.IsMatch(s, @"(?i)\bs\d{1,2}\s?e\d{1,3}\b");
}

/// Mise à plat des textes pour la recherche : minuscules, sans accents, ponctuation en espaces.
public static class CatalogFold
{
    public static string Fold(string s)
    {
        var folded = Uni.Fold(s);
        var o = new StringBuilder(folded.Length);
        var lastSpace = true;
        foreach (var r in folded.EnumerateRunes())
        {
            if (Uni.IsAlnum(r)) { o.Append(r.ToString()); lastSpace = false; }
            else if (!lastSpace) { o.Append(' '); lastSpace = true; }
        }
        if (lastSpace && o.Length > 0) o.Length--;
        return o.ToString();
    }
}

/// Index de recherche des chaînes et du catalogue : préparé une fois (en tâche de fond), interrogé à chaque frappe.
/// Tolère accents, casse, préfixes, une petite faute par mot (≥ 4 lettres), le numéro de chaîne et le nom du groupe.
public sealed class IPTVSearchIndex
{
    sealed record Row(int Index, string Name, byte[][] Tokens, string Group, int? Number);

    readonly List<Row> rows;
    public IReadOnlyList<IPTVEntry> Entries { get; }
    /// Noms de chaînes : comparés par leur clé normalisée (« canal + sport » = « CANAL+SPORT »).
    readonly bool channelNames;

    public IPTVSearchIndex(IReadOnlyList<IPTVEntry> entries, bool channelNames = false)
    {
        Entries = entries;
        this.channelNames = channelNames;
        rows = entries.Select((e, i) =>
        {
            var n = channelNames ? ChannelName.Key(e.Name) : CatalogFold.Fold(e.Name);
            return new Row(i, n, n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Encoding.UTF8.GetBytes).ToArray(),
                           CatalogFold.Fold(e.Group), e.Number);
        }).ToList();
    }

    /// Les meilleures correspondances, au plus `limit`.
    /// À pertinence égale, les favoris et le pays choisi passent devant, sans jamais doubler une correspondance plus exacte.
    public List<IPTVEntry> Search(string query, ISet<IPTVKind>? kinds = null, int limit = 200, ISet<string>? favorites = null,
                                  string? country = null)
    {
        var q = channelNames ? ChannelName.SearchKey(query) : CatalogFold.Fold(query);
        if (q.Length == 0) return [];
        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Encoding.UTF8.GetBytes).ToArray();
        int? number = int.TryParse(q, out var nb) ? nb : null;
        var scored = new List<(int Index, double Score)>();
        foreach (var r in rows)
        {
            if (kinds != null && !kinds.Contains(Entries[r.Index].Kind)) continue;
            var score = 0.0;
            if (number != null && r.Number == number) score += 100;
            if (r.Name == q) score += 60; else if (r.Name.StartsWith(q, StringComparison.Ordinal)) score += 40;
            var all = true;
            foreach (var w in words)
            {
                var best = 0.0;
                foreach (var t in r.Tokens)
                {
                    if (t.AsSpan().SequenceEqual(w)) { best = 10; break; }
                    if (t.Length >= w.Length && t.AsSpan().StartsWith(w)) { best = Math.Max(best, 7); continue; }
                    // une faute : seulement si le mot commence pareil (première ou deuxième lettre), sinon trop coûteux
                    if (best < 4 && w.Length >= 4 && t.Length >= 3 && (t[0] == w[0] || (t.Length > 1 && t[1] == w[1])) && CloseEnough(t, w))
                        best = 4;
                }
                if (best == 0 && r.Group.Contains(Encoding.UTF8.GetString(w))) best = 2;
                if (best == 0) { all = false; break; }
                score += best;
            }
            if (!all)
            {
                // la frappe tient dans le nom sans être un début de mot (« ance 5 »)
                if (r.Name.Contains(q)) score += 25; else if (score < 25) continue;
            }
            if (score > 0)
            {
                var e = Entries[r.Index];
                var bonus = (favorites?.Contains(e.Id) == true ? 3 : 0) + (country != null && e.Country == country ? 2 : 0);
                scored.Add((r.Index, score + bonus - r.Name.Length / 200.0));   // à égalité, le nom le plus court
            }
        }
        return scored.OrderByDescending(s => s.Score).ThenBy(s => s.Index).Take(limit).Select(s => Entries[s.Index]).ToList();
    }

    /// Une seule faute (lettre en trop, en moins, différente, ou deux lettres inversées) entre le mot tapé et le
    /// début d'un mot du nom.
    internal static bool CloseEnough(byte[] token, byte[] word)
    {
        foreach (var len in new[] { word.Length, word.Length + 1, word.Length - 1 })
            if (len > 0 && len <= token.Length && Osa(token.AsSpan(0, len), word) <= 1) return true;
        return false;
    }

    /// Distance d'édition avec inversion de deux lettres voisines (Damerau restreinte), sur des mots courts.
    internal static int Osa(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        if (Math.Abs(a.Length - b.Length) > 1) return 2;
        var w = b.Length + 1;
        var prev2 = new int[w];
        var prev = Enumerable.Range(0, w).ToArray();
        var cur = new int[w];
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            var rowMin = cur[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                var v = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) v = Math.Min(v, prev2[j - 2] + 1);
                cur[j] = v;
                rowMin = Math.Min(rowMin, v);
            }
            if (rowMin > 1) return 2;   // au-delà d'une faute : inutile de continuer
            (prev2, prev, cur) = (prev, cur, prev2);
        }
        return prev[b.Length];
    }
}

/// Guide des programmes (XMLTV) : ce qui passe maintenant et ensuite, par chaîne.
public sealed class ProgramGuide
{
    public sealed record Program(DateTimeOffset Start, DateTimeOffset Stop, string Title, string? Detail = null);

    public Dictionary<string, List<Program>> Programs { get; }

    public ProgramGuide(Dictionary<string, List<Program>>? programs = null) { Programs = programs ?? []; }

    public static ProgramGuide Parse(Stream data, DateTimeOffset? keepFrom = null, DateTimeOffset? until = null)
    {
        var from = keepFrom ?? DateTimeOffset.Now.AddHours(-6);
        var to = until ?? DateTimeOffset.Now.AddHours(36);
        var outp = new Dictionary<string, List<Program>>();
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true };
            using var r = XmlReader.Create(data, settings);
            (string Channel, DateTimeOffset Start, DateTimeOffset Stop)? current = null;
            string title = "", desc = "", field = "";
            while (r.Read())
            {
                switch (r.NodeType)
                {
                    case XmlNodeType.Element:
                        if (r.Name == "programme" && r.GetAttribute("channel") is { } ch && Date(r.GetAttribute("start")) is { } s
                            && Date(r.GetAttribute("stop")) is { } e && e > from && s < to)
                        {
                            current = (ch.ToLowerInvariant(), s, e); title = ""; desc = "";
                            if (r.IsEmptyElement) { Add(); }
                        }
                        field = r.Name;
                        break;
                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                        if (current == null) break;
                        if (field == "title") title += r.Value; else if (field == "desc") desc += r.Value;
                        break;
                    case XmlNodeType.EndElement:
                        if (r.Name == "programme") Add();
                        field = "";
                        break;
                }
            }
            void Add()
            {
                if (current is not { } c) return;
                var t = title.Trim();
                if (!outp.TryGetValue(c.Channel, out var l)) outp[c.Channel] = l = [];
                l.Add(new Program(c.Start, c.Stop, t.Length == 0 ? "Programme" : t, desc.Length == 0 ? null : desc.Trim()));
                current = null;
            }
        }
        catch (XmlException) { }
        foreach (var l in outp.Values) l.Sort((a, b) => a.Start.CompareTo(b.Start));
        return new ProgramGuide(outp);
    }

    /// (maintenant, ensuite) pour une chaîne (tvg-id, insensible à la casse).
    public (Program? Now, Program? Next) NowNext(string? channel, DateTimeOffset? at = null)
    {
        var date = at ?? DateTimeOffset.Now;
        if (channel == null || !Programs.TryGetValue(channel.ToLowerInvariant(), out var list)) return (null, null);
        var i = list.FindIndex(p => p.Start <= date && date < p.Stop);
        if (i < 0) return (null, list.FirstOrDefault(p => p.Start > date));
        return (list[i], i + 1 < list.Count ? list[i + 1] : null);
    }

    /// « 20250101203000 +0100 »
    internal static DateTimeOffset? Date(string? s)
    {
        if (s == null) return null;
        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Length < 14) return null;
        var basePart = parts[0][..14];
        if (!DateTime.TryParseExact(basePart, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return null;
        var offset = TimeSpan.Zero;
        if (parts.Length > 1 && parts[1].Length == 5 && (parts[1][0] == '+' || parts[1][0] == '-')
            && int.TryParse(parts[1][1..3], out var hh) && int.TryParse(parts[1][3..5], out var mm))
        {
            offset = new TimeSpan(hh, mm, 0);
            if (parts[1][0] == '-') offset = -offset;
        }
        return new DateTimeOffset(dt, offset);
    }
}
