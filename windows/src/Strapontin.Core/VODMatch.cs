using System.Text;

namespace Strapontin.Core;

/// Rapprochement des films et séries IPTV avec TMDb, pour qu'un titre n'ait qu'une fiche quelle que soit la source.
///
/// Prudent : mieux vaut un titre non reconnu (rangé dans « Autres titres IPTV ») qu'une mauvaise fiche.
public static class VODMatch
{
    /// Titre normalisé pour comparer : sans pays ni qualité, minuscules, sans accents ni ponctuation,
    /// « & » = « et », chiffres romains II–IX en chiffres, article de tête ignoré.
    public static string Normalize(string title) => FastKey(title).Key;

    /// Mentions techniques qui ne font pas partie du titre (langue, qualité, édition).
    static readonly HashSet<string> Noise =
    [
        "hd", "fhd", "uhd", "4k", "8k", "sd", "1080p", "720p", "2160p", "480p", "hevc", "x264", "x265", "h264", "h265", "10bit",
        "multi", "vf", "vff", "vfq", "vfi", "vo", "vost", "vostfr", "truefrench", "french", "subfrench", "dual", "hdr", "hdr10", "dv",
        "imax", "remastered", "extended", "uncut", "unrated", "bluray", "webrip", "webdl", "web", "dl", "hdtv", "cam", "ts",
        "netflix", "nf", "amzn", "dsnp", "vip", "new", "sub", "subs", "dub", "dubbed", "eng", "fr", "en",
    ];
    static readonly Dictionary<string, string> Roman = new()
    {
        ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9",
    };

    static bool AllDigits(string s) => s.All(char.IsDigit);

    /// Position du « S01E02 » (ou « S01 E02 ») dans les mots d'un nom.
    internal static int? EpisodeIndex(IReadOnlyList<string> words)
    {
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w.Length < 2 || w[0] != 's' || !char.IsDigit(w[1])) continue;
            var rest = w[1..];
            var e = rest.IndexOf('e');
            if (e >= 0 && AllDigits(rest[..e]) && rest.Length > e + 1 && AllDigits(rest[(e + 1)..])) return i;
            if (AllDigits(rest) && i + 1 < words.Count && words[i + 1].Length > 1 && words[i + 1][0] == 'e' && AllDigits(words[i + 1][1..]))
                return i;
        }
        return null;
    }

    static List<string> Words(string s) => System.Text.RegularExpressions.Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
        .Where(w => w.Length > 0).ToList();

    /// Saison et épisode d'un nom de playlist (« The Bear S01 E02 » → (1, 2)).
    public static (int Season, int Episode)? Episode(string name)
    {
        var words = Words(name);
        if (EpisodeIndex(words) is not { } i) return null;
        var w = words[i][1..];
        var e = w.IndexOf('e');
        if (e >= 0 && int.TryParse(w[..e], out var s) && int.TryParse(w[(e + 1)..], out var ep)) return (s, ep);
        if (int.TryParse(w, out var s2) && int.TryParse(words[i + 1][1..], out var ep2)) return (s2, ep2);
        return null;
    }

    /// Titre et année d'un nom de fournisseur, sans expressions régulières (des centaines de milliers de titres) :
    /// « FR | Dune (2021) [MULTI] 4K » → (« dune », 2021). Le pays en tête et les mentions techniques tombent ;
    /// l'année est le dernier nombre de 1900 à 2099 qui n'est pas tout le titre (« 1917 (2019) » → « 1917 », 2019).
    public static (string Key, int? Year) FastKey(string raw)
    {
        var (_, rest) = IPTVCountry.StripPrefix(ChannelName.Decorate(raw));
        var folded = Uni.Fold(rest);
        var words = new List<string>();
        var cur = new StringBuilder();
        foreach (var r in folded.EnumerateRunes())
        {
            if (Uni.IsAlnum(r)) cur.Append(r.ToString());
            else
            {
                if (cur.Length > 0) { words.Add(cur.ToString()); cur.Clear(); }
                if (r.Value == '&') words.Add("et");
            }
        }
        if (cur.Length > 0) words.Add(cur.ToString());
        // série de playlist : on s'arrête avant « S01E02 » / « S01 E02 »
        if (EpisodeIndex(words) is { } ei) words = words.Take(ei).ToList();
        int? year = null;
        var yi = words.FindLastIndex(w => w.Length == 4 && int.TryParse(w, out var y) && y is >= 1900 and <= 2099);
        if (yi >= 0 && words.Count > 1) { year = int.Parse(words[yi]); words.RemoveAt(yi); }
        words = words.Where(w => !Noise.Contains(w)).Select(w => Roman.GetValueOrDefault(w, w)).ToList();
        if (words.Count > 1 && words[0] is "the" or "le" or "la" or "les" or "l") words.RemoveAt(0);
        return (string.Join(' ', words), year);
    }

    /// Clé d'un titre IPTV : même film en VF, MULTI, 4K… → même clé.
    public static string Key(IPTVKind kind, string title, int? year)
    {
        var k = FastKey(title);
        return $"{(kind == IPTVKind.Series ? "tv" : "movie")}|{k.Key}|{(year ?? k.Year)?.ToString() ?? ""}";
    }

    /// Le bon résultat TMDb, ou null si aucun n'est sûr. Il faut le même titre (exact ou original) ; l'année départage,
    /// et une année trop différente écarte le résultat.
    public static TMDbSearchResult? Best(IReadOnlyList<TMDbSearchResult> results, string title, int? year, IReadOnlyDictionary<int, string>? originalTitles = null)
    {
        var want = Normalize(title);
        if (want.Length == 0) return null;
        var scored = new List<(TMDbSearchResult R, int Score)>();
        for (var rank = 0; rank < Math.Min(10, results.Count); rank++)
        {
            var r = results[rank];
            var names = new[] { r.Title, originalTitles?.GetValueOrDefault(r.Id) }.OfType<string>().Select(Normalize).ToList();
            var same = names.Contains(want);
            var close = !same && names.Any(n => n.StartsWith(want + " ") || want.StartsWith(n + " "));
            if (!same && !close) continue;
            var score = same ? 100 : 40;
            if (year is { } y && r.Year is { } ry)
            {
                var d = Math.Abs(ry - y);
                if (d == 0) score += 50; else if (d == 1) score += 25; else if (d > 2) continue;
            }
            else if (year != null && r.Year == null) score -= 10;
            score -= rank * 3;
            scored.Add((r, score));
        }
        if (scored.Count == 0) return null;
        var top = scored.MaxBy(s => s.Score);
        // titre seulement approché, sans année pour confirmer : pas assez sûr
        return top.Score < 60 ? null : top.R;
    }
}

/// Un film ou une série d'une playlist, réduit à l'essentiel pour la retrouver depuis une fiche TMDb.
public sealed record VODRef
{
    public string Id { get; init; } = "";
    public IPTVKind Kind { get; init; }
    /// Nom tel que le fournisseur l'écrit (pour distinguer les versions : VF, VOSTFR, 4K…).
    public string Name { get; init; } = "";
    public string Key { get; init; } = "";
    public int? Year { get; init; }
    public int? Tmdb { get; init; }
    /// Xtream : identifiant du film (stream_id) ou de la série (series_id), et extension du fichier.
    public int? Stream { get; init; }
    public string? Ext { get; init; }
    /// Playlist sans API : adresse du film ou de l'épisode, et numéros d'épisode.
    public string? Url { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public string? Poster { get; init; }

    public VODRef() { }

    public VODRef(string id, IPTVKind kind, string name, int? tmdb = null, int? stream = null, string? ext = null, string? url = null,
                  int? season = null, int? episode = null, string? poster = null, int? year = null)
    {
        var k = VODMatch.FastKey(name);
        Id = id; Kind = kind; Name = name; Key = k.Key; Year = year ?? k.Year; Tmdb = tmdb;
        Stream = stream; Ext = ext; Url = url; Season = season; Episode = episode; Poster = poster;
    }
}

/// Index des films et séries d'IPTV : clé de titre et identifiant TMDb → versions. Recherche « à l'envers » : on part
/// de la fiche TMDb ouverte, aucune requête réseau.
public sealed class VODLookup
{
    public IReadOnlyList<VODRef> Refs { get; }
    readonly Dictionary<string, List<int>> byKey = [];
    readonly Dictionary<int, List<int>> byTmdb = [];

    public VODLookup(IReadOnlyList<VODRef>? refs = null)
    {
        Refs = refs ?? [];
        for (var i = 0; i < Refs.Count; i++)
        {
            var r = Refs[i];
            var k = $"{r.Kind}|{r.Key}";
            if (!byKey.TryGetValue(k, out var l)) byKey[k] = l = [];
            l.Add(i);
            if (r.Tmdb is > 0 and var t)
            {
                if (!byTmdb.TryGetValue(t, out var lt)) byTmdb[t] = lt = [];
                lt.Add(i);
            }
        }
    }

    public int Count => Refs.Count;

    /// Versions d'un titre : par identifiant TMDb si le fournisseur le donne, sinon par titre (et titres originaux) et
    /// année (à un an près ; une version sans année est acceptée).
    public List<VODRef> Find(IPTVKind kind, int? tmdbId, IEnumerable<string> titles, int? year)
    {
        var outp = new List<VODRef>();
        var seen = new HashSet<string>();
        if (tmdbId is { } t && byTmdb.TryGetValue(t, out var list))
            foreach (var i in list) if (Refs[i].Kind == kind && seen.Add(Refs[i].Id)) outp.Add(Refs[i]);
        foreach (var title in titles)
        {
            var k = VODMatch.FastKey(title).Key;
            if (k.Length == 0 || !byKey.TryGetValue($"{kind}|{k}", out var l)) continue;
            foreach (var i in l)
            {
                var r = Refs[i];
                if (year is { } y && r.Year is { } ry && Math.Abs(ry - y) > 1) continue;
                if (r.Tmdb is { } rt && tmdbId is { } tt && rt > 0 && rt != tt) continue;
                if (seen.Add(r.Id)) outp.Add(r);
            }
        }
        return outp;
    }

    /// Recherche par le nom (« Autres titres IPTV » dans la recherche) : un résultat par titre.
    public List<VODRef> Search(string query, int limit = 30)
    {
        var q = VODMatch.FastKey(query).Key;
        if (q.Length < 2) return [];
        var outp = new List<VODRef>();
        var seen = new HashSet<string>();
        var prefix = new List<VODRef>();
        foreach (var r in Refs.Where(r => r.Episode == null || r.Episode == 1))
        {
            if (!r.Key.Contains(q) || !seen.Add($"{r.Kind}|{r.Key}|{r.Year ?? 0}")) continue;
            if (r.Key == q || r.Key.StartsWith(q)) prefix.Add(r); else outp.Add(r);
            if (prefix.Count >= limit) break;
        }
        return prefix.Concat(outp).Take(limit).ToList();
    }

    /// Épisodes d'une série de playlist sans API (mêmes clé et type, avec numéros).
    public List<VODRef> Episodes(VODRef r) =>
        (byKey.GetValueOrDefault($"{r.Kind}|{r.Key}") ?? []).Select(i => Refs[i]).Where(x => x.Episode != null)
            .OrderBy(x => x.Season ?? 0).ThenBy(x => x.Episode ?? 0).ToList();
}
