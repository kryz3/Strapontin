using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;

namespace Strapontin.Core;

public sealed class TorznabException : Exception
{
    public int? HttpCode { get; }
    public int? ApiCode { get; }

    TorznabException(string message, int? http = null, int? api = null) : base(message) { HttpCode = http; ApiCode = api; }

    public static TorznabException NoKey() => new("Renseigne l'adresse et la clé API de ton indexeur dans les réglages.");
    public static TorznabException Unreachable(string u) => new($"Indexeur injoignable ({u}). Vérifie ta connexion, ou tes DNS si ton FAI bloque l'API.");
    public static TorznabException Http(int c) => c == 429
        ? new("L'indexeur limite les requêtes : réessaie dans quelques secondes.", c)
        : new($"L'indexeur a répondu {c}.", c);
    // 100 à 102 : erreurs d'identifiants dans la spec Newznab/Torznab
    public static TorznabException Api(int c, string d) => c is >= 100 and <= 102
        ? new($"Clé API refusée ({d}). Il faut la clé API, pas la passkey.", api: c)
        : new($"Indexeur : {d} (code {c}).", api: c);
    public static TorznabException NotTorznab() => new("La réponse n'est pas du Torznab : vérifie l'adresse et le chemin (/api).");
    public static TorznabException NoDownload() => new("Ce résultat n'a ni lien .torrent ni magnet.");
}

/// Un résultat de recherche ou du flux RSS.
public sealed record TorznabItem
{
    public string Id => Guid.Length == 0 ? (Link ?? Title) : Guid;
    /// Nom de la release. Certains indexeurs y collent le titre français entre parenthèses à la fin :
    /// « The Bear S01 MULTi 1080p WEB H264-FW (The Bear : Sur place ou à emporter) ».
    public string Title { get; set; } = "";
    public string Guid { get; set; } = "";
    public string? Link { get; set; }          // URL du .torrent (enclosure ou <link>)
    public string? Magnet { get; set; }
    public string? InfoHash { get; set; }
    public string? DetailsUrl { get; set; }    // page du torrent sur le site (<comments>)
    public long Size { get; set; }
    public int? Seeders { get; set; }
    public int? Peers { get; set; }
    public int? Grabs { get; set; }
    public List<int> Categories { get; set; } = [];
    public string? ImdbId { get; set; }
    public int? TmdbId { get; set; }
    public DateTimeOffset? Published { get; set; }
    /// 0 = freeleech, 1 = compte entièrement dans le ratio.
    public double? DownloadFactor { get; set; }
    public int? Leechers { get; set; }
    public int? Season { get; set; }
    /// Source qui a donné ce résultat (plusieurs indexeurs) : c'est chez elle qu'on récupère le torrent.
    public string? SourceId { get; set; }

    public bool IsFreeleech => DownloadFactor == 0;

    /// Nom de release sans le titre ajouté entre parenthèses.
    public string ReleaseName => Split(Title).Release;
    /// Titre (souvent français) ajouté par l'indexeur entre parenthèses, s'il y en a un.
    public string? SiteTitle => Split(Title).Extra;

    internal static (string Release, string? Extra) Split(string t)
    {
        if (!t.EndsWith(')')) return (t, null);
        var open = t.LastIndexOf(" (", StringComparison.Ordinal);
        if (open < 0) return (t, null);
        var inner = t[(open + 2)..^1];
        // « (2024) » ou « (Jodorowsky's Dune) » : on ne retire que du texte, pas une année seule
        if (int.TryParse(inner, out _)) return (t, null);
        return (t[..open], inner);
    }
}

public sealed record TorznabCategory(int Id, string Name, List<TorznabCategory> Subcategories);

/// Ce que l'indexeur déclare savoir faire (t=caps).
public sealed class TorznabCaps
{
    public List<TorznabCategory> Categories { get; } = [];
    /// mode ("search", "tv-search", "movie-search") → paramètres acceptés
    public Dictionary<string, HashSet<string>> Searching { get; } = [];
    public bool Supports(string mode, string param) => Searching.TryGetValue(mode, out var s) && s.Contains(param);
}

public abstract record TorrentPayload
{
    public sealed record File(byte[] Data, string Name) : TorrentPayload;
    public sealed record MagnetLink(string Uri) : TorrentPayload;
}

/// Client Torznab générique (Jackett, Prowlarr ou un indexeur qui expose directement l'API).
/// Adresse = l'URL complète de l'API (ex. https://indexeur.exemple/api), clé API personnelle (pas une passkey).
/// Limite courante : 100 résultats par page.
public sealed class TorznabClient : IIndexerSource
{
    /// Catégories Newznab standard.
    public static readonly List<int> DefaultMovieCategories = [2000];
    public static readonly List<int> DefaultTVCategories = [5000];

    public List<int> MovieCategories { get; }
    public List<int> TvCategories { get; }
    /// Adresse de l'API, sans espaces ni « / » final.
    public string Endpoint => endpoint;

    readonly string endpoint;
    readonly string apiKey;
    readonly HttpClient http;
    TorznabCaps? cachedCaps;

    /// `endpoint` : URL complète de l'API Torznab. `handler` : pour les tests (réponses simulées sans réseau).
    public TorznabClient(string endpoint, string apiKey, List<int>? movieCategories = null, List<int>? tvCategories = null,
                         HttpMessageHandler? handler = null)
    {
        var e = endpoint.Trim();
        while (e.EndsWith('/')) e = e[..^1];
        this.endpoint = e;
        MovieCategories = movieCategories is { Count: > 0 } ? movieCategories : DefaultMovieCategories;
        TvCategories = tvCategories is { Count: > 0 } ? tvCategories : DefaultTVCategories;
        // une espace collée avec la clé fait échouer l'authentification
        this.apiKey = apiKey.Trim();
        // les redirections sont suivies à la main : un .torrent peut rediriger vers un magnet:
        http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All })
        { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Strapontin/1.0");
    }

    // requêtes

    internal async Task<byte[]> Get(Dictionary<string, string> prms)
    {
        if (apiKey.Length == 0) throw TorznabException.NoKey();
        var all = new Dictionary<string, string>(prms);
        all.TryAdd("apikey", apiKey);
        var sep = endpoint.Contains('?') ? "&" : "?";
        var url = endpoint + sep + string.Join("&", all.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        HttpResponseMessage resp;
        byte[] data;
        try
        {
            resp = await SendFollowing(url);
            data = await resp.Content.ReadAsByteArrayAsync();
        }
        catch (TorznabException) { throw; }
        catch { throw TorznabException.Unreachable(endpoint); }
        using (resp)
        {
            var code = (int)resp.StatusCode;
            // certains indexeurs renvoient <error> avec un code HTTP 4xx : on lit le corps d'abord
            if (TorznabParser.Error(data) is { } err) throw TorznabException.Api(err.Code, err.Description);
            // mauvaise clé : certains indexeurs répondent 401 avec une page HTML, pas un <error> XML
            if (code is 401 or 403) throw TorznabException.Api(100, $"HTTP {code}");
            if (code >= 400) throw TorznabException.Http(code);
            if (resp.Content.Headers.ContentType?.MediaType?.Contains("html") == true) throw TorznabException.NotTorznab();
            return data;
        }
    }

    /// Suit jusqu'à 10 redirections http(s) ; une redirection vers magnet: lève MagnetRedirect.
    async Task<HttpResponseMessage> SendFollowing(string url)
    {
        var current = new Uri(url);
        for (var i = 0; i < 10; i++)
        {
            var resp = await http.GetAsync(current);
            var code = (int)resp.StatusCode;
            if (code is >= 300 and < 400 && resp.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                if (next.Scheme == "magnet" || loc.OriginalString.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                {
                    resp.Dispose();
                    throw new MagnetRedirect(loc.OriginalString);
                }
                resp.Dispose();
                current = next;
                continue;
            }
            return resp;
        }
        throw new HttpRequestException("trop de redirections");
    }

    sealed class MagnetRedirect(string magnet) : Exception("magnet") { public string Magnet { get; } = magnet; }

    public async Task<TorznabCaps> Caps()
    {
        if (cachedCaps != null) return cachedCaps;
        var c = TorznabParser.Caps(await Get(new() { ["t"] = "caps" }));
        cachedCaps = c;
        return c;
    }

    async Task<TorznabCaps?> TryCaps() { try { return await Caps(); } catch { return null; } }

    /// Recherche libre. `query` vide = derniers ajouts (c'est ce que fait le « RSS » de Radarr/Sonarr).
    public async Task<List<TorznabItem>> Search(string query, IEnumerable<int>? categories = null, int limit = 100, int offset = 0)
    {
        var p = new Dictionary<string, string> { ["t"] = "search", ["limit"] = limit.ToString(), ["offset"] = offset.ToString() };
        if (query.Length > 0) p["q"] = query;
        var cats = categories?.ToList() ?? [];
        if (cats.Count > 0) p["cat"] = string.Join(",", cats);
        return TorznabParser.Items(await Get(p));
    }

    /// Recherche d'un film, par identifiant TMDb/IMDb si l'indexeur le gère, sinon par titre (+ année).
    public async Task<List<TorznabItem>> SearchMovie(string title, int? year, int? tmdbId, string? imdbId)
    {
        var caps = await TryCaps();
        var cat = string.Join(",", MovieCategories);
        var ids = new List<Dictionary<string, string>>();
        if (tmdbId != null && caps?.Supports("movie-search", "tmdbid") == true) ids.Add(new() { ["tmdbid"] = tmdbId.Value.ToString() });
        if (imdbId != null && caps?.Supports("movie-search", "imdbid") == true) ids.Add(new() { ["imdbid"] = imdbId });
        // un identifiant peut manquer sur l'indexeur (pas renseigné sur la fiche) : on passe au suivant, puis au titre
        foreach (var byId in ids)
        {
            byId.TryAdd("t", "movie"); byId.TryAdd("cat", cat); byId.TryAdd("limit", "100");
            var items = TorznabParser.Items(await Get(byId));
            if (items.Count > 0) return items;
        }
        var q = string.Join(" ", new[] { title, year?.ToString() }.OfType<string>());
        return await Search(q, MovieCategories);
    }

    /// Recherche d'une série / saison / épisode : par TVDB, par IMDb et par titre, résultats réunis sans doublon.
    /// Sur beaucoup d'indexeurs, chaque identifiant n'est renseigné que sur une partie des releases. Le tri (bonne œuvre
    /// via tmdbid, bonne saison) se fait ensuite avec AutoGrab.Matches.
    public async Task<List<TorznabItem>> SearchTV(string title, IEnumerable<string>? otherTitles, int? season, int? episode,
                                                  string? imdbId, int? tvdbId = null)
    {
        var caps = await TryCaps();
        var bas = new Dictionary<string, string> { ["t"] = "tvsearch", ["cat"] = string.Join(",", TvCategories) };
        if (season != null) bas["season"] = season.Value.ToString();
        if (episode != null) bas["ep"] = episode.Value.ToString();
        var tries = new List<Dictionary<string, string>>();
        if (tvdbId != null && caps?.Supports("tv-search", "tvdbid") != false) tries.Add(new() { ["tvdbid"] = tvdbId.Value.ToString() });
        if (imdbId != null && caps?.Supports("tv-search", "imdbid") != false) tries.Add(new() { ["imdbid"] = imdbId });
        var seen = new HashSet<string>();
        foreach (var t in new[] { title }.Concat(otherTitles ?? []))
            if (t.Length > 0 && seen.Add(t.ToLowerInvariant())) tries.Add(new() { ["q"] = t });
        var all = new List<TorznabItem>();
        var ids = new HashSet<string>();
        foreach (var t in tries)
        {
            var p = new Dictionary<string, string>(bas);
            foreach (var kv in t) p[kv.Key] = kv.Value;
            foreach (var it in await Pages(p)) if (ids.Add(it.Id)) all.Add(it);
        }
        return all;
    }

    /// Jusqu'à 3 pages de 100 (une série longue peut dépasser 100 épisodes et packs).
    internal async Task<List<TorznabItem>> Pages(Dictionary<string, string> p, int max = 3)
    {
        var all = new List<TorznabItem>();
        for (var page = 0; page < max; page++)
        {
            var q = new Dictionary<string, string>(p) { ["limit"] = "100", ["offset"] = (page * 100).ToString() };
            var items = TorznabParser.Items(await Get(q));
            all.AddRange(items);
            if (items.Count < 100) break;
        }
        return all;
    }

    /// Récupère le .torrent (avec la clé dans l'URL fournie par l'indexeur).
    /// Si l'indexeur redirige vers un magnet, on le renvoie à la place.
    public async Task<TorrentPayload> FetchTorrent(TorznabItem item)
    {
        if (item.Link is not { } link || !Uri.TryCreate(link, UriKind.Absolute, out var url))
        {
            if (item.Magnet is { } m0) return new TorrentPayload.MagnetLink(m0);
            throw TorznabException.NoDownload();
        }
        HttpResponseMessage resp;
        byte[] data;
        try
        {
            resp = await SendFollowing(url.AbsoluteUri);
            data = await resp.Content.ReadAsByteArrayAsync();
        }
        catch (MagnetRedirect mr) { return new TorrentPayload.MagnetLink(mr.Magnet); }
        catch
        {
            if (item.Magnet is { } m1) return new TorrentPayload.MagnetLink(m1);
            throw TorznabException.Unreachable(url.Host);
        }
        using (resp)
        {
            var code = (int)resp.StatusCode;
            if (TorznabParser.Error(data) is { } err) throw TorznabException.Api(err.Code, err.Description);
            if (code >= 400) throw TorznabException.Http(code);
            // un .torrent est un dictionnaire bencodé : il commence par « d »
            if (data.Length == 0 || data[0] != (byte)'d')
            {
                if (item.Magnet is { } m2) return new TorrentPayload.MagnetLink(m2);
                throw TorznabException.Http(code);
            }
            return new TorrentPayload.File(data, FileName(item));
        }
    }

    internal static string FileName(TorznabItem item)
    {
        var safe = string.Join("_", item.Title.Split('/', '\\', ':'));
        foreach (var c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
        return safe + ".torrent";
    }
}

// XML

internal static class TorznabParser
{
    public static (int Code, string Description)? Error(byte[] data)
    {
        // réponse d'erreur : <error code="100" description="Incorrect user credentials"/>
        var head = Encoding.UTF8.GetString(data, 0, Math.Min(600, data.Length));
        if (!head.Contains("<error")) return null;
        var h = new Handler();
        h.Parse(data);
        return h.ErrorValue;
    }

    public static List<TorznabItem> Items(byte[] data)
    {
        var h = new Handler();
        if (!h.Parse(data) || !h.SawRss) throw TorznabException.NotTorznab();
        return h.ItemsList;
    }

    public static TorznabCaps Caps(byte[] data)
    {
        var h = new Handler();
        if (!h.Parse(data) || !h.SawCaps) throw TorznabException.NotTorznab();
        return h.CapsValue;
    }

    internal static DateTimeOffset? ParseDate(string t)
    {
        // « Mon, 02 Dec 2026 19:53:40 +0000 »
        string[] formats = ["ddd, dd MMM yyyy HH:mm:ss zzz", "ddd, d MMM yyyy HH:mm:ss zzz"];
        var s = System.Text.RegularExpressions.Regex.Replace(t.Trim(), @"([+-]\d{2})(\d{2})$", "$1:$2");
        return DateTimeOffset.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    sealed class Handler
    {
        public List<TorznabItem> ItemsList { get; } = [];
        public TorznabCaps CapsValue { get; } = new();
        public (int, string)? ErrorValue;
        public bool SawRss, SawCaps;

        TorznabItem? cur;
        readonly StringBuilder text = new();
        readonly List<TorznabCategory> catStack = [];

        public bool Parse(byte[] data)
        {
            try
            {
                using var ms = new MemoryStream(data);
#pragma warning disable SYSLIB0014
                using var r = new XmlTextReader(ms) { Namespaces = false, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
#pragma warning restore SYSLIB0014
                while (r.Read())
                {
                    switch (r.NodeType)
                    {
                        case XmlNodeType.Element:
                        {
                            var name = r.Name;
                            var attrs = new Dictionary<string, string>();
                            if (r.HasAttributes)
                            {
                                while (r.MoveToNextAttribute()) attrs[r.Name] = r.Value;
                                r.MoveToElement();
                            }
                            var empty = r.IsEmptyElement;
                            Start(name, attrs);
                            if (empty) End(name);
                            break;
                        }
                        case XmlNodeType.Text:
                        case XmlNodeType.CDATA:
                        case XmlNodeType.SignificantWhitespace:
                        case XmlNodeType.Whitespace:
                            text.Append(r.Value);
                            break;
                        case XmlNodeType.EndElement:
                            End(r.Name);
                            break;
                    }
                }
                return true;
            }
            catch (XmlException) { return false; }
        }

        void Start(string name, Dictionary<string, string> a)
        {
            text.Clear();
            switch (name)
            {
                case "rss": case "channel": SawRss = true; break;
                case "caps": SawCaps = true; break;
                case "error":
                    ErrorValue = (int.TryParse(a.GetValueOrDefault("code"), out var c) ? c : 0, a.GetValueOrDefault("description") ?? "erreur inconnue");
                    break;
                case "item": cur = new TorznabItem(); break;
                case "enclosure":
                    if (cur == null) break;
                    if (a.GetValueOrDefault("url") is { } u) cur.Link = u;
                    if (long.TryParse(a.GetValueOrDefault("length"), out var l) && cur.Size == 0) cur.Size = l;
                    break;
                case "torznab:attr": case "newznab:attr": case "attr":
                {
                    if (cur == null || a.GetValueOrDefault("name") is not { } n || a.GetValueOrDefault("value") is not { } v) break;
                    switch (n)
                    {
                        case "seeders": cur.Seeders = ParseInt(v); break;
                        case "peers": cur.Peers = ParseInt(v); break;
                        case "leechers": cur.Leechers = ParseInt(v); break;
                        case "season": cur.Season = ParseInt(v); break;
                        case "grabs": cur.Grabs = ParseInt(v); break;
                        case "size": if (long.TryParse(v, out var s)) cur.Size = s; break;
                        case "category": if (ParseInt(v) is { } cat) cur.Categories.Add(cat); break;
                        case "magneturl": cur.Magnet = v; break;
                        case "infohash": cur.InfoHash = v; break;
                        case "imdbid": case "imdb": if (v.Length > 0) cur.ImdbId = v.StartsWith("tt") ? v : "tt" + v; break;
                        case "tmdbid": cur.TmdbId = ParseInt(v); break;
                        case "downloadvolumefactor":
                            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) cur.DownloadFactor = f;
                            break;
                    }
                    break;
                }
                case "category": case "subcat":
                    // dans t=caps uniquement (dans un <item>, <category> est un élément texte)
                    if (cur != null || ParseInt(a.GetValueOrDefault("id")) is not { } id) break;
                    catStack.Add(new TorznabCategory(id, a.GetValueOrDefault("name") ?? "", []));
                    break;
                case "search": case "tv-search": case "movie-search": case "music-search": case "book-search":
                    if (!SawCaps) break;
                    if (a.GetValueOrDefault("available") == "yes")
                    {
                        var ps = (a.GetValueOrDefault("supportedParams") ?? "q").Split(',').Select(x => x.Trim());
                        CapsValue.Searching[name] = ps.ToHashSet();
                    }
                    break;
            }
        }

        void End(string name)
        {
            var t = text.ToString().Trim();
            if (cur != null)
            {
                switch (name)
                {
                    case "title": cur.Title = t; break;
                    case "guid": cur.Guid = t; break;
                    case "link": if (cur.Link == null && t.Length > 0) cur.Link = t; break;
                    case "comments": cur.DetailsUrl = t; break;
                    case "size": if (long.TryParse(t, out var s)) cur.Size = s; break;
                    case "pubDate": cur.Published = ParseDate(t); break;
                    case "item":
                        if (cur.Link?.StartsWith("magnet:") == true) { cur.Magnet ??= cur.Link; cur.Link = null; }
                        ItemsList.Add(cur);
                        cur = null;
                        break;
                }
            }
            else if ((name == "category" || name == "subcat") && catStack.Count > 0)
            {
                var last = catStack[^1];
                catStack.RemoveAt(catStack.Count - 1);
                if (catStack.Count == 0) CapsValue.Categories.Add(last);
                else catStack[^1].Subcategories.Add(last);
            }
            text.Clear();
        }

        static int? ParseInt(string? s) => int.TryParse(s, out var i) ? i : null;
    }
}
