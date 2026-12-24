using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Strapontin.Core;

/// Fournisseurs « Xtream Codes » : la playlist M3U est une adresse `get.php?username=…&password=…` ; leur API donne le
/// catalogue à la demande proprement rangé (films, séries avec saisons et épisodes, catégories, résumés, affiches).
public sealed record XtreamAccount(string Base, string Username, string Password)
{
    /// Reconnaît une adresse de playlist Xtream (`/get.php?username=…&password=…`).
    public static XtreamAccount? FromPlaylistUrl(string playlistUrl)
    {
        if (!Uri.TryCreate(playlistUrl, UriKind.Absolute, out var u)) return null;
        if (!(u.AbsolutePath.EndsWith("get.php") || u.AbsolutePath.EndsWith("player_api.php"))) return null;
        var q = ParseQuery(u.Query);
        if (!q.TryGetValue("username", out var user) || !q.TryGetValue("password", out var pass)) return null;
        var port = u.IsDefaultPort ? "" : $":{u.Port}";
        return new XtreamAccount($"{u.Scheme}://{u.Host}{port}", user, pass);
    }

    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var outp = new Dictionary<string, string>();
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var k = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            var v = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace("+", " "));
            outp.TryAdd(k, v);
        }
        return outp;
    }

    public string Api(string action, Dictionary<string, string>? extra = null)
    {
        var items = new List<(string, string)> { ("username", Username), ("password", Password), ("action", action) };
        if (extra != null) items.AddRange(extra.Select(kv => (kv.Key, kv.Value)));
        return Base + "/player_api.php?" + string.Join("&", items.Select(i => $"{Uri.EscapeDataString(i.Item1)}={Uri.EscapeDataString(i.Item2)}"));
    }

    /// Le compte d'une adresse de flux Xtream (`/live/<id>/<mdp>/123.ts`, `/movie/…`, `/series/…`).
    public static XtreamAccount? FromStreamUrl(string streamUrl)
    {
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out var u) || u.Host.Length == 0) return null;
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (parts.Length < 4 || parts[^4] is not ("live" or "movie" or "series")) return null;
        var port = u.IsDefaultPort ? "" : $":{u.Port}";
        return new XtreamAccount($"{u.Scheme}://{u.Host}{port}", parts[^3], parts[^2]);
    }

    /// L'adresse qui donne l'état du compte (`player_api.php` sans action).
    public string StatusUrl => $"{Base}/player_api.php?username={Uri.EscapeDataString(Username)}&password={Uri.EscapeDataString(Password)}";

    public string LiveUrl(int id, string ext = "ts") => $"{Base}/live/{Username}/{Password}/{id}.{ext}";
    public string MovieUrl(int id, string ext) => $"{Base}/movie/{Username}/{Password}/{id}.{ext}";
    public string EpisodeUrl(string id, string ext) => $"{Base}/series/{Username}/{Password}/{id}.{ext}";
}

/// Un film ou une série du catalogue à la demande.
public sealed record VODItem(string Id, IPTVKind Kind, string Name, string? Poster, string Category, string? Plot, double? Rating,
                             int? Year, int? TmdbId, string? Url, int? SeriesId);

public sealed record VODEpisode(string Id, int Season, int Episode, string Title, string? Plot, string? Still, string? Duration, string Url);

/// L'état d'un abonnement Xtream (`user_info` de `player_api.php`) : expiré, suspendu, connexions…
public sealed record XtreamAccountStatus(bool Authenticated, string Status, DateTimeOffset? Expires, int? ActiveConnections, int? MaxConnections)
{
    public static XtreamAccountStatus? Parse(string data)
    {
        if (Json.ParseNode(data) is not JsonObject j || j["user_info"] is not JsonObject info) return null;
        var exp = XtreamParser.Dbl(info["exp_date"]);
        return new XtreamAccountStatus(XtreamParser.Int(info["auth"]) == 1, info["status"].AsText() ?? "",
                                       exp is > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)exp.Value) : null,
                                       XtreamParser.Int(info["active_cons"]), XtreamParser.Int(info["max_connections"]));
    }

    /// Ce qui empêche de regarder, en clair ; null si le compte est utilisable.
    /// `countConnections` : seulement quand un flux vient d'être refusé (sinon ce lecteur peut être la connexion comptée).
    public string? Problem(DateTimeOffset? now = null, TimeZoneInfo? zone = null, bool countConnections = true)
    {
        if (!Authenticated) return "Identifiants IPTV refusés par le serveur : vérifie l'adresse de la playlist.";
        string Day(DateTimeOffset d) => TimeZoneInfo.ConvertTime(d, zone ?? TimeZoneInfo.Local).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        switch (Status.ToLowerInvariant())
        {
            case "expired":
                return "Abonnement IPTV expiré" + (Expires is { } e0 ? $" le {Day(e0)}" : "") + " : renouvelle-le chez ton fournisseur.";
            case "banned": return "Compte IPTV suspendu par le fournisseur (statut « Banned »).";
            case "disabled": return "Compte IPTV désactivé par le fournisseur (statut « Disabled »).";
            case "active" or "":
                if (Expires is { } e && e < (now ?? DateTimeOffset.Now)) return $"Abonnement IPTV expiré le {Day(e)} : renouvelle-le chez ton fournisseur.";
                if (countConnections && ActiveConnections is { } a && MaxConnections is { } m && m > 0 && a >= m)
                    return $"Nombre maximal de connexions atteint ({a}/{m}) : un autre appareil regarde déjà avec ce compte.";
                return null;
            default: return $"Compte IPTV refusé par le serveur (statut « {Status} »).";
        }
    }
}

public static class XtreamParser
{
    internal static int? Int(JsonNode? v) => v switch
    {
        JsonValue j when j.TryGetValue<int>(out var i) => i,
        JsonValue j when j.TryGetValue<long>(out var l) => (int)l,
        JsonValue j when j.TryGetValue<double>(out var d) && d == Math.Floor(d) => (int)d,
        JsonValue j when j.TryGetValue<string>(out var s) && int.TryParse(s, out var i2) => i2,
        _ => null,
    };

    internal static double? Dbl(JsonNode? v) => v switch
    {
        JsonValue j when j.TryGetValue<double>(out var d) => d,
        JsonValue j when j.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float,
                                                                             System.Globalization.CultureInfo.InvariantCulture, out var d2) => d2,
        _ => null,
    };

    static string? NonEmpty(JsonNode? v) => v.AsText() is { Length: > 0 } s ? s : null;

    static List<JsonObject> List(string data) => (Json.ParseNode(data) as JsonArray)?.OfType<JsonObject>().ToList() ?? [];

    public static Dictionary<string, string> Categories(string data)
    {
        var outp = new Dictionary<string, string>();
        foreach (var c in List(data))
            if (c["category_id"].AsText() is { } id && c.Str("category_name") is { } n) outp[id] = n;
        return outp;
    }

    public static List<VODItem> Movies(string data, XtreamAccount account, Dictionary<string, string> categories) =>
        List(data).Select(m =>
        {
            if (Int(m["stream_id"]) is not { } id || m.Str("name") is not { } name) return null;
            var ext = NonEmpty(m["container_extension"]) ?? "mp4";
            var cat = m["category_id"].AsText() is { } ci && categories.TryGetValue(ci, out var cn) ? cn : "Films";
            return new VODItem($"xt-movie-{id}", IPTVKind.Movie, name, NonEmpty(m["stream_icon"]), cat, m.Str("plot"), Dbl(m["rating"]),
                               Int(m["year"]) ?? VODTitle.Year(name), Int(m["tmdb"]) ?? Int(m["tmdb_id"]), account.MovieUrl(id, ext), null);
        }).OfType<VODItem>().ToList();

    public static List<VODItem> Series(string data, Dictionary<string, string> categories) =>
        List(data).Select(s =>
        {
            if (Int(s["series_id"]) is not { } id || s.Str("name") is not { } name) return null;
            var cat = s["category_id"].AsText() is { } ci && categories.TryGetValue(ci, out var cn) ? cn : "Séries";
            var year = s.Str("releaseDate") is { Length: >= 4 } rd && int.TryParse(rd[..4], out var y) ? y : VODTitle.Year(name);
            return new VODItem($"xt-series-{id}", IPTVKind.Series, name, NonEmpty(s["cover"]), cat, s.Str("plot"), Dbl(s["rating"]),
                               year, Int(s["tmdb"]) ?? Int(s["tmdb_id"]), null, id);
        }).OfType<VODItem>().ToList();

    /// get_live_streams : les chaînes, rangées par catégorie. Identifiants stables « <playlist>/x<stream_id> ».
    public static List<IPTVEntry> LiveChannels(string data, XtreamAccount account, Dictionary<string, string> categories, string playlist) =>
        List(data).Select(c =>
        {
            if (Int(c["stream_id"]) is not { } id || c.Str("name") is not { } name) return null;
            var group = c["category_id"].AsText() is { } ci && categories.TryGetValue(ci, out var cn) ? cn : "Autres";
            var tvg = NonEmpty(c["epg_channel_id"]);
            return new IPTVEntry
            {
                Id = $"{playlist}/x{id}", Name = name, Url = account.LiveUrl(id), TvgId = tvg, Logo = NonEmpty(c["stream_icon"]),
                Group = group, Number = Int(c["num"]), Kind = IPTVKind.Live, Playlist = playlist,
                Country = IPTVCountry.Detect(null, group, name, tvg),
            };
        }).OfType<IPTVEntry>().ToList();

    /// get_vod_streams / get_series : l'index léger des films et séries (pas d'adresse, rebâtie à la lecture).
    public static List<VODRef> VodRefs(string data, IPTVKind kind) =>
        List(data).Select(m =>
        {
            var idKey = kind == IPTVKind.Series ? "series_id" : "stream_id";
            if (Int(m[idKey]) is not { } id || m.Str("name") is not { } name) return null;
            var ext = NonEmpty(m["container_extension"]);
            var year = Int(m["year"]) ?? (m.Str("releaseDate") is { Length: >= 4 } rd && int.TryParse(rd[..4], out var y) ? y : null);
            var poster = NonEmpty(m[kind == IPTVKind.Series ? "cover" : "stream_icon"]);
            return new VODRef($"x{(kind == IPTVKind.Series ? "s" : "m")}{id}", kind, name, tmdb: Int(m["tmdb"]) ?? Int(m["tmdb_id"]),
                              stream: id, ext: ext, poster: poster, year: year is >= 1900 and <= 2099 ? year : null);
        }).OfType<VODRef>().ToList();

    /// get_short_epg : ce qui passe et la suite (titres en base64).
    public static List<ProgramGuide.Program> ShortEpg(string data)
    {
        if (Json.ParseNode(data) is not JsonObject root) return [];
        static string? Text(JsonNode? v)
        {
            if (v.AsText() is not { } s) return null;
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); } catch { return s; }
        }
        return root.Objs("epg_listings").Select(e =>
        {
            if (Dbl(e["start_timestamp"]) is not { } start || Dbl(e["stop_timestamp"]) is not { } stop || Text(e["title"]) is not { } t) return null;
            return new ProgramGuide.Program(DateTimeOffset.FromUnixTimeSeconds((long)start), DateTimeOffset.FromUnixTimeSeconds((long)stop), t,
                                            Text(e["description"]));
        }).OfType<ProgramGuide.Program>().ToList();
    }

    /// get_series_info : épisodes par saison.
    public static List<VODEpisode> Episodes(string data, XtreamAccount account)
    {
        if (Json.ParseNode(data) is not JsonObject root || root["episodes"] is not JsonObject bySeason) return [];
        var outp = new List<VODEpisode>();
        foreach (var (key, value) in bySeason)
        {
            foreach (var e in (value as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                if (e["id"].AsText() is not { } id) continue;
                var info = e.Obj("info");
                var ext = NonEmpty(e["container_extension"]) ?? "mp4";
                var n = Int(e["episode_num"]) ?? 0;
                outp.Add(new VODEpisode(id, Int(e["season"]) ?? (int.TryParse(key, out var k) ? k : 1), n,
                                        e.Str("title") ?? $"Épisode {n}", info.Str("plot"), info.Str("movie_image"),
                                        info.Str("duration"), account.EpisodeUrl(id, ext)));
            }
        }
        return RenumberAbsolute(outp.OrderBy(x => x.Season).ThenBy(x => x.Episode).ToList());
    }

    /// Certains fournisseurs numérotent les épisodes d'un bout à l'autre de la série (saison 2 : 23, 24…) : on les
    /// ramène à la numérotation par saison de TMDb (1, 2…) quand une saison reprend exactement là où la précédente
    /// s'arrête. Une saison incomplète (5 à 10 seulement) garde ses numéros.
    public static List<VODEpisode> RenumberAbsolute(List<VODEpisode> list)
    {
        var outp = list.ToList();
        var lastOf = list.GroupBy(e => e.Season).ToDictionary(g => g.Key, g => g.Max(e => e.Episode));
        foreach (var s in list.Select(e => e.Season).Distinct().Where(s => s > 1))
        {
            var idx = Enumerable.Range(0, outp.Count).Where(i => outp[i].Season == s).OrderBy(i => outp[i].Episode).ToList();
            var nums = idx.Select(i => outp[i].Episode).ToList();
            if (nums.Count == 0) continue;
            var first = nums[0];
            if (first <= 1 || !lastOf.TryGetValue(s - 1, out var prev) || first != prev + 1
                || !nums.SequenceEqual(Enumerable.Range(first, nums.Count))) continue;
            for (var i = 0; i < idx.Count; i++) outp[idx[i]] = outp[idx[i]] with { Episode = i + 1 };
        }
        return outp;
    }
}

/// Titres du catalogue IPTV, souvent bruités (« FR | Dune (2021) [MULTI] 4K ») : le titre et l'année pour TMDb.
public static class VODTitle
{
    public static string Clean(string name)
    {
        var s = name;
        // préfixes de langue ou de fournisseur : « FR | », « |FR| », « VF - »
        s = Regex.Replace(s, @"^\s*(\|?[A-Z]{2,4}\|?\s*[|:\-]\s*)+", "");
        s = Regex.Replace(s, @"[\[\(][^\]\)]*(multi|vf|vostfr|4k|uhd|hd|fhd|sd|1080p|720p|hdr)[^\]\)]*[\]\)]", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(4K|UHD|FHD|HD|SD|HEVC|MULTI|VF|VOSTFR|1080p|720p|HDR)\b", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\(\s*(19|20)\d{2}\s*\)", "");
        s = Regex.Replace(s, @"\s+-\s*(19|20)\d{2}\s*$", "");
        return Regex.Replace(s, @"\s{2,}", " ").Trim(' ', '-', '|', ':');
    }

    public static int? Year(string name)
    {
        var m = Regex.Match(name, @"\b(19|20)\d{2}\b");
        return m.Success ? int.Parse(m.Value) : null;
    }
}
