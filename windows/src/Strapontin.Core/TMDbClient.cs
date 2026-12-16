using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace Strapontin.Core;

public sealed class TMDbException(string message) : Exception(message)
{
    public static TMDbException BadKey() => new("Clé TMDb refusée. Vérifie-la dans les réglages.");
    public static TMDbException Http(int code) => new($"TMDb a répondu {code}.");
    public static TMDbException RateLimited() => new("TMDb limite les requêtes, réessaie plus tard.");
}

public sealed record TMDbSearchResult(int Id, MediaKind Kind, string Title, int? Year, string Overview, string? PosterPath)
{
    /// Pour afficher une fiche connue (un suivi, par ex.) avec les mêmes cartes que les résultats TMDb.
    public static TMDbSearchResult Known(MediaKind kind, int tmdbId, string title, int? year, string? posterPath) =>
        new(tmdbId, kind, title, year, "", posterPath);

    public string Key => Media.MakeKey(Kind, Id);
}

/// Client TMDb. IMDb n'a pas d'API publique : l'identifiant IMDb vient de TMDb, la note IMDb d'OMDb si une clé est fournie.
public sealed partial class TMDbClient
{
    readonly string key;
    readonly string language;
    readonly string omdbKey;

    public TMDbClient(string key, string language = "fr-FR", string omdbKey = "")
    {
        this.key = key.Trim();
        this.language = language;
        this.omdbKey = omdbKey.Trim();
    }

    public string Language => language;

    /// Un seul client HTTP pour toute l'app : connexions réutilisées au lieu d'une nouvelle poignée de main à chaque
    /// client créé.
    public static readonly HttpClient Http = MakeHttp();

    static HttpClient MakeHttp()
    {
        var h = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 8,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Strapontin-Windows");
        return c;
    }

    /// Durée de vie en cache d'une réponse selon la requête : fiches et saisons longtemps, recherches et tendances moins.
    internal static TimeSpan Ttl(string path)
    {
        if (path.StartsWith("/search")) return TimeSpan.FromMinutes(30);
        if (path.StartsWith("/trending") || path.EndsWith("/popular")) return TimeSpan.FromHours(3);
        if (path == "/configuration") return TimeSpan.Zero;
        return TimeSpan.FromHours(24);
    }

    internal async Task<JsonObject> Get(string path, Dictionary<string, string>? prms = null)
    {
        prms ??= [];
        var ttl = Ttl(path);
        var cacheKey = path + "?" + string.Join("&", prms.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))
                       + "&language=" + language;
        byte[] data = ttl > TimeSpan.Zero
            ? await TMDbCache.Shared.Data(cacheKey, ttl, () => Fetch(path, prms))
            : await Fetch(path, prms);
        try { return JsonNode.Parse(data) as JsonObject ?? []; } catch { return []; }
    }

    async Task<byte[]> Fetch(string path, Dictionary<string, string> prms)
    {
        var items = prms.ToList();
        items.Add(new("language", language));
        var bearer = key.StartsWith("eyJ");
        if (!bearer) items.Add(new("api_key", key));
        var url = "https://api.themoviedb.org/3" + path + "?" + string.Join("&", items.Select(i => $"{Uri.EscapeDataString(i.Key)}={Uri.EscapeDataString(i.Value)}"));
        for (var i = 0; i < 4; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (bearer) req.Headers.Authorization = new("Bearer", key);   // jeton v4
            using var resp = await Http.SendAsync(req);
            var code = (int)resp.StatusCode;
            if (code == 429) { await Task.Delay(2000); continue; }
            if (code == 401) throw TMDbException.BadKey();
            if (code is < 200 or >= 300) throw TMDbException.Http(code);
            return await resp.Content.ReadAsByteArrayAsync();
        }
        throw TMDbException.RateLimited();
    }

    public async Task Check() => await Get("/configuration");

    static int? YearOf(string date) => date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : null;
    static string DateOf(JsonObject r) => r.Str("release_date") ?? r.Str("first_air_date") ?? "";
    static string TitleOf(JsonObject r) => r.Str("title") ?? r.Str("name") ?? "?";

    static TMDbSearchResult ToResult(JsonObject r, int id, MediaKind kind) =>
        new(id, kind, TitleOf(r), YearOf(DateOf(r)), r.Str("overview") ?? "", r.Str("poster_path"));

    public async Task<List<TMDbSearchResult>> Search(MediaKind kind, string title, int? year)
    {
        var prms = new Dictionary<string, string> { ["query"] = title, ["include_adult"] = "false" };
        if (year != null) prms[kind == MediaKind.Movie ? "year" : "first_air_date_year"] = year.Value.ToString();
        var res = (await Get($"/search/{kind.Raw()}", prms)).Objs("results");
        if (res.Count == 0 && year != null)
            res = (await Get($"/search/{kind.Raw()}", new() { ["query"] = title, ["include_adult"] = "false" })).Objs("results");
        return res.Select(r => r.Int("id") is { } id ? ToResult(r, id, kind) : null).OfType<TMDbSearchResult>().ToList();
    }

    public async Task<TMDbSearchResult?> BestMatch(MediaKind kind, string title, int? year)
    {
        var res = await Search(kind, title, year);
        if (year != null && res.Take(5).FirstOrDefault(r => r.Year == year) is { } exact) return exact;
        return res.FirstOrDefault();
    }

    public async Task<Media> Details(MediaKind kind, int id)
    {
        var d = await Get($"/{kind.Raw()}/{id}", new()
        {
            ["append_to_response"] = "external_ids,credits,images,release_dates,content_ratings",
            ["include_image_language"] = $"{language[..2]},en,null",
        });
        var m = new Media(id, kind, TitleOf(d))
        {
            OriginalTitle = d.Str("original_title") ?? d.Str("original_name"),
            Year = YearOf(DateOf(d)),
            Overview = d.Str("overview"),
            PosterPath = d.Str("poster_path"),
            BackdropPath = d.Str("backdrop_path"),
            ImdbId = d.Str("imdb_id") ?? d.Obj("external_ids").Str("imdb_id"),
            TvdbId = d.Obj("external_ids").Int("tvdb_id"),
            Rating = d.Dbl("vote_average"),
            Genres = d.Objs("genres").Select(g => g.Str("name")).OfType<string>().ToList(),
            Runtime = d.Int("runtime") ?? d.FirstInt("episode_run_time"),
            Tagline = d.Str("tagline") is { Length: > 0 } t ? t : null,
            SeasonCount = d.Int("number_of_seasons"),
        };
        // logo du titre (comme sur Apple TV), dans la langue choisie de préférence ; pas les .svg
        var logos = d.Obj("images").Objs("logos")
            .Where(l => !(l.Str("file_path")?.ToLowerInvariant().EndsWith(".svg") ?? true)).ToList();
        var lang = language[..2];
        m.LogoPath = (logos.FirstOrDefault(l => l.Str("iso_639_1") == lang) ?? logos.FirstOrDefault(l => l.Str("iso_639_1") == "en")
                      ?? logos.FirstOrDefault()).Str("file_path");
        m.Cast = d.Obj("credits").Objs("cast").Take(15)
            .Select(c => c.Int("id") is { } cid && c.Str("name") is { } n ? new CastMember(cid, n, c.Str("character"), c.Str("profile_path")) : null)
            .OfType<CastMember>().ToList();
        m.Certification = Certification(d, kind, language[^2..]);
        if (m.ImdbId is { } imdb && omdbKey.Length > 0) m.ImdbRating = await ImdbRating(imdb);
        return m;
    }

    internal static string? Certification(JsonObject d, MediaKind kind, string country)
    {
        if (kind == MediaKind.Movie)
        {
            var results = d.Obj("release_dates").Objs("results");
            foreach (var c in new[] { country, "US" })
            {
                var dates = results.FirstOrDefault(r => r.Str("iso_3166_1") == c).Objs("release_dates");
                if (dates.Select(x => x.Str("certification")).FirstOrDefault(x => !string.IsNullOrEmpty(x)) is { } cert) return cert;
            }
        }
        else
        {
            var results = d.Obj("content_ratings").Objs("results");
            foreach (var c in new[] { country, "US" })
                if (results.FirstOrDefault(r => r.Str("iso_3166_1") == c).Str("rating") is { Length: > 0 } r) return r;
        }
        return null;
    }

    public async Task<Dictionary<int, EpisodeInfo>> SeasonEpisodes(int tvId, int season)
    {
        try { return Episodes(await Get($"/tv/{tvId}/season/{season}")); }
        catch { return []; }
    }

    internal static Dictionary<int, EpisodeInfo> Episodes(JsonObject d)
    {
        var outp = new Dictionary<int, EpisodeInfo>();
        foreach (var e in d.Objs("episodes"))
        {
            if (e.Int("episode_number") is not { } n) continue;
            var info = new EpisodeInfo(e.Str("name"), e.Str("overview"), e.Str("still_path"))
            {
                AirDate = e.Str("air_date") is { Length: > 0 } a ? a : null,
                Runtime = e.Int("runtime") is > 0 and var rt ? rt : null,
            };
            if (e.Dbl("vote_average") is > 0 and var v) info.Rating = v;
            var crew = e.Objs("crew");
            List<string>? Names(HashSet<string> jobs)
            {
                var l = crew.Where(c => jobs.Contains(c.Str("job") ?? "")).Select(c => c.Str("name")).OfType<string>().Distinct().ToList();
                return l.Count == 0 ? null : l;
            }
            info.Directors = Names(["Director"]);
            info.Writers = Names(["Writer", "Screenplay", "Teleplay", "Story"]);
            outp[n] = info;
        }
        return outp;
    }

    public static string? ImageUrl(string? path, string size = "w780") => path == null ? null : $"https://image.tmdb.org/t/p/{size}{path}";

    async Task<string?> ImdbRating(string imdbId)
    {
        try
        {
            var s = await Http.GetStringAsync($"https://www.omdbapi.com/?i={Uri.EscapeDataString(imdbId)}&apikey={Uri.EscapeDataString(omdbKey)}");
            var r = JsonNode.Parse(s).Str("imdbRating");
            return r is null or "N/A" ? null : r;
        }
        catch { return null; }
    }

    /// Télécharge une image TMDb dans le cache si elle n'y est pas déjà.
    public static async Task<bool> DownloadImage(string? path, string size, string dest)
    {
        if (path == null) return false;
        if (File.Exists(dest)) return true;
        try
        {
            using var resp = await Http.GetAsync($"https://image.tmdb.org/t/p/{size}{path}");
            if (resp.StatusCode != HttpStatusCode.OK) return false;
            var data = await resp.Content.ReadAsByteArrayAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var tmp = dest + ".part";
            await File.WriteAllBytesAsync(tmp, data);
            File.Move(tmp, dest, true);
            return true;
        }
        catch { return false; }
    }

    // Tendances et recherche (TMDbClient+Discover)

    /// Tendances de la semaine (films ou séries).
    public async Task<List<TMDbSearchResult>> Trending(MediaKind kind) => Results(await Get($"/trending/{kind.Raw()}/week"), kind);

    /// Films / séries populaires en ce moment.
    public async Task<List<TMDbSearchResult>> Popular(MediaKind kind) => Results(await Get($"/{kind.Raw()}/popular"), kind);

    /// Numéros des saisons d'une série (sans les « spéciaux », saison 0).
    public async Task<List<int>> SeasonNumbers(int tvId)
    {
        try
        {
            var d = await Get($"/tv/{tvId}");
            return d.Objs("seasons").Select(s => s.Int("season_number")).OfType<int>().Where(n => n > 0).Order().ToList();
        }
        catch { return []; }
    }

    static List<TMDbSearchResult> Results(JsonObject d, MediaKind kind) =>
        d.Objs("results").Select(r => r.Int("id") is { } id ? ToResult(r, id, kind) : null).OfType<TMDbSearchResult>().ToList();

    /// Recommandations TMDb à partir d'un titre (« Parce que tu as aimé … »).
    public async Task<List<TMDbPick>> Recommendations(MediaKind kind, int id, string? because) =>
        Picks(await Get($"/{kind.Raw()}/{id}/recommendations"), kind, because);

    /// Découverte guidée par les genres préférés (« | » = l'un ou l'autre), titres bien notés et assez votés.
    public Task<List<TMDbPick>> Discover(MediaKind kind, List<int> genres, int page = 1) =>
        Discover(kind, new DiscoverQuery { Genres = genres, Page = page });

    /// Découverte avec filtres (genre, tri, note, durée, époque).
    public async Task<List<TMDbPick>> Discover(MediaKind kind, DiscoverQuery q) =>
        Picks(await Get($"/discover/{kind.Raw()}", q.Params(kind)), kind, null);

    /// Dernier épisode diffusé d'une série (« aaaa-mm-jj », saison, épisode).
    public async Task<(string Date, int Season, int Episode)?> LastAired(int tvId)
    {
        try
        {
            var e = (await Get($"/tv/{tvId}")).Obj("last_episode_to_air");
            if (e.Str("air_date") is { } date && e.Int("season_number") is { } s && e.Int("episode_number") is { } n) return (date, s, n);
        }
        catch { }
        return null;
    }

    /// Les titres les plus connus d'une personne (rôles et réalisations), les plus votés d'abord.
    public async Task<List<TMDbSearchResult>> KnownFor(int personId)
    {
        var d = await Get($"/person/{personId}/combined_credits");
        var all = d.Objs("cast").Concat(d.Objs("crew").Where(c => c.Str("job") == "Director"));
        var seen = new HashSet<string>();
        var list = new List<(TMDbSearchResult, int)>();
        foreach (var r in all)
        {
            if (r.Int("id") is not { } id || MediaKindExt.Parse(r.Str("media_type")) is not { } kind || r.Str("poster_path") == null
                || !seen.Add($"{kind.Raw()}:{id}")) continue;
            var genres = r.Ints("genre_ids");
            if (kind == MediaKind.Tv && genres.Intersect([10767, 10763, 99]).Any()) continue;   // talk-shows, actualités
            list.Add((ToResult(r, id, kind), r.Int("vote_count") ?? 0));
        }
        return list.Where(x => x.Item2 >= 50).OrderByDescending(x => x.Item2).Select(x => x.Item1).ToList();
    }

    /// Titres similaires (mots-clés et genres proches) : complète les recommandations.
    public async Task<List<TMDbPick>> Similar(MediaKind kind, int id) => Picks(await Get($"/{kind.Raw()}/{id}/similar"), kind, null);

    /// Démarrage à froid : les mieux notés.
    public async Task<List<TMDbPick>> TopRated(MediaKind kind) => Picks(await Get($"/{kind.Raw()}/top_rated"), kind, null);

    /// Genres de TMDb dans la langue choisie : nom → identifiant.
    public async Task<Dictionary<string, int>> GenreIds(MediaKind kind)
    {
        var outp = new Dictionary<string, int>();
        foreach (var g in (await Get($"/genre/{kind.Raw()}/list")).Objs("genres"))
            if (g.Int("id") is { } id && g.Str("name") is { } name) outp[name] = id;
        return outp;
    }

    internal static List<TMDbPick> Picks(JsonObject d, MediaKind kind, string? because) =>
        d.Objs("results").Select(r => r.Int("id") is { } id
            ? new TMDbPick(id, kind, TitleOf(r), YearOf(DateOf(r)), r.Str("overview") ?? "", r.Str("poster_path"), r.Str("backdrop_path"),
                           r.Ints("genre_ids"), r.Dbl("vote_average") ?? 0, r.Int("vote_count") ?? 0, r.Dbl("popularity") ?? 0, because)
            : null).OfType<TMDbPick>().ToList();

    // Personnes (TMDbClient+People)

    public async Task<List<TMDbPerson>> SearchPeople(string query) =>
        People((await Get("/search/person", new() { ["query"] = query, ["include_adult"] = "false" })).Objs("results"));

    public async Task<TMDbPersonDetails> Person(int id)
    {
        var d = await Get($"/person/{id}", new() { ["append_to_response"] = "combined_credits" });
        var p = People([d]).FirstOrDefault() ?? new TMDbPerson(id, "?", null, null, [], 0);
        var cast = d.Obj("combined_credits").Objs("cast");
        var crew = d.Obj("combined_credits").Objs("crew");
        // un acteur : ses rôles ; un réalisateur ou un scénariste : ses films
        var list = cast.Count == 0 ? crew : cast;
        return new TMDbPersonDetails(p, d.Str("biography") ?? "", d.Str("birthday"), d.Str("place_of_birth"), Filmography(list));
    }

    internal static List<TMDbPerson> People(List<JsonObject> list) =>
        list.Select(r => r.Int("id") is { } id && r.Str("name") is { } name
            ? new TMDbPerson(id, name, r.Str("profile_path"), r.Str("known_for_department"),
                             r.Objs("known_for").Select(k => k.Str("title") ?? k.Str("name")).OfType<string>().Take(3).ToList(),
                             r.Dbl("popularity") ?? 0)
            : null).OfType<TMDbPerson>().ToList();

    /// Films et séries, sans doublon (un rôle récurrent dans une série compte une fois), sans les apparitions dans
    /// des talk-shows et sans fiche sans affiche quand il y en a avec ; du plus récent au plus ancien, les titres
    /// à venir en tête.
    public static List<TMDbSearchResult> Filmography(List<JsonObject> list)
    {
        var seen = new HashSet<string>();
        var outp = new List<(TMDbSearchResult R, string Date)>();
        foreach (var r in list)
        {
            if (r.Int("id") is not { } id || r.Str("media_type") is not { } type || MediaKindExt.Parse(type) is not { } kind) continue;
            var genres = r.Ints("genre_ids");
            if (kind == MediaKind.Tv && genres.Intersect([10767, 10763]).Any()) continue;   // talk-show, actualités
            if (!seen.Add($"{type}:{id}")) continue;
            outp.Add((ToResult(r, id, kind), DateOf(r)));
        }
        var withPoster = outp.Where(x => x.R.PosterPath != null).ToList();
        var kept = withPoster.Count >= 4 ? withPoster : outp;
        return kept.OrderBy(x => x.Date.Length == 0 ? 0 : 1)   // sans date (à venir) en tête
            .ThenByDescending(x => x.Date, StringComparer.Ordinal).Select(x => x.R).ToList();
    }
}

/// Une personne (acteur, réalisateur…) trouvée sur TMDb.
public sealed record TMDbPerson(int Id, string Name, string? ProfilePath, string? Department, List<string> KnownFor, double Popularity);

/// La page d'une personne : biographie et filmographie (films et séries réunis).
public sealed record TMDbPersonDetails(TMDbPerson Person, string Biography, string? Birthday, string? PlaceOfBirth, List<TMDbSearchResult> Credits);

/// Filtres de la découverte TMDb.
public sealed record DiscoverQuery
{
    public enum SortOrder { Popular, Rated, Recent }
    public List<int> Genres { get; init; } = [];
    /// Tous les genres (« , ») plutôt que l'un d'eux (« | »).
    public bool AllGenres { get; init; }
    public SortOrder Sort { get; init; } = SortOrder.Popular;
    public int MinVotes { get; init; } = 200;
    public double? MinRating { get; init; } = 6.5;
    public int? MaxRuntime { get; init; }
    public int? YearFrom { get; init; }
    public int? YearTo { get; init; }
    public int Page { get; init; } = 1;

    public Dictionary<string, string> Params(MediaKind kind, DateTime? todayOverride = null)
    {
        var dateField = kind == MediaKind.Movie ? "primary_release_date" : "first_air_date";
        var sort = Sort switch { SortOrder.Rated => "vote_average.desc", SortOrder.Recent => $"{dateField}.desc", _ => "popularity.desc" };
        var p = new Dictionary<string, string>
        {
            ["sort_by"] = sort, ["vote_count.gte"] = MinVotes.ToString(), ["include_adult"] = "false", ["page"] = Page.ToString(),
        };
        if (MinRating is { } r) p["vote_average.gte"] = r.ToString(CultureInfo.InvariantCulture);
        if (Genres.Count > 0) p["with_genres"] = string.Join(AllGenres ? "," : "|", Genres);
        if (MaxRuntime is { } m) { p["with_runtime.lte"] = m.ToString(); p["with_runtime.gte"] = "60"; }
        if (YearFrom is { } y) p[$"{dateField}.gte"] = $"{y}-01-01";
        // jamais au-delà d'aujourd'hui : pas de titres annoncés sans date en tête des « récents »
        var today = (todayOverride ?? DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (YearTo is { } yt) { var e = $"{yt}-12-31"; p[$"{dateField}.lte"] = string.CompareOrdinal(e, today) < 0 ? e : today; }
        else if (Sort == SortOrder.Recent) p[$"{dateField}.lte"] = today;
        return p;
    }
}
