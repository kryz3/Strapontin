using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Strapontin.Core;

public sealed class SiteIndexerException : Exception
{
    public enum Reason { NeedsLogin, UnsupportedMethod, Unreachable, Http, Challenge, LayoutChanged, NoMagnet, AllAddressesFailed }
    public Reason Why { get; }
    public string Host { get; init; } = "";
    /// AllAddressesFailed : l'erreur de la première adresse (celle des réglages si elle est forcée).
    public SiteIndexerException? First { get; init; }
    public List<string> Others { get; init; } = [];

    SiteIndexerException(string message, Reason why) : base(message) { Why = why; }

    public static SiteIndexerException NeedsLogin() => new("Ce site demande un compte : seuls les sites publics sont gérés comme source « site ».", Reason.NeedsLogin);
    /// Méthode de recherche que le moteur ne sait pas faire (ni GET ni POST).
    public static SiteIndexerException UnsupportedMethod(string m) =>
        new($"Ce site cherche avec la méthode « {m.ToUpperInvariant()} », que Strapontin ne gère pas.", Reason.UnsupportedMethod);
    /// Hôte, et la vraie cause réseau (DNS, délai, TLS…).
    public static SiteIndexerException Unreachable(string h, string reason) =>
        new($"{h} ne répond pas : {reason}.", Reason.Unreachable) { Host = h, Detail = reason };
    public static SiteIndexerException Http(int c, string h) =>
        new($"{h} répond {c} ({NetworkReason.Http(c)}).", Reason.Http) { Host = h, Code = c };
    public static SiteIndexerException Challenge(string h) =>
        new($"{h} est protégé par Cloudflare (vérification anti-robot) : Strapontin ne peut pas le lire. Désactive cette source ou choisis un autre site.", Reason.Challenge) { Host = h };
    /// Le site répond, mais sa page ne correspond plus à la définition (aucune ligne de résultats reconnue).
    public static SiteIndexerException LayoutChanged(string h) =>
        new($"{h} répond, mais sa page ne correspond plus à la définition Prowlarr (aucun résultat reconnu). Mets la définition à jour dans les réglages, ou retire ce site.", Reason.LayoutChanged) { Host = h };
    public static SiteIndexerException NoMagnet() => new("Lien de téléchargement introuvable sur la page du torrent.", Reason.NoMagnet);

    /// Toutes les adresses ont échoué.
    public static SiteIndexerException AllAddressesFailed(SiteIndexerException first, string? forced, List<string> others)
    {
        var s = first.Message;
        if (forced != null) s = $"L'adresse mise dans les réglages ({forced}) ne marche pas : " + s;
        if (others.Count == 0)
        {
            if (forced != null) s += " La définition ne propose pas d'autre adresse : vide le champ « Adresse du site » ou mets la nouvelle.";
        }
        else s += " Autres adresses de la définition essayées, sans succès : " + string.Join(" ; ", others) + ".";
        return new(s, Reason.AllAddressesFailed) { First = first, Others = others, Host = first.Host };
    }

    string Detail { get; init; } = "";
    int Code { get; init; }

    /// Échec qui ne passera pas en réessayant (le site est protégé, ou le moteur ne sait pas le lire).
    /// « page non reconnue » n'en fait pas partie : elle peut venir d'un site momentanément vide.
    public bool IsPermanent => Why switch
    {
        Reason.NeedsLogin or Reason.UnsupportedMethod or Reason.Challenge => true,
        Reason.AllAddressesFailed => First?.Why == Reason.Challenge && Others.All(o => o.Contains("Cloudflare")),
        _ => false,
    };

    /// Court, pour la liste des adresses essayées.
    internal string Short => Why switch
    {
        Reason.Unreachable => $"{Host} ({Detail})",
        Reason.Http => $"{Host} ({Code})",
        Reason.Challenge => $"{Host} (Cloudflare)",
        Reason.LayoutChanged => $"{Host} (page non reconnue)",
        _ => Message,
    };
}

/// Source « site » : un site public lu d'après sa définition Cardigann (voir SiteDefinition). Même moteur que sur Mac.
public sealed class SiteIndexer : IIndexerSource
{
    public List<int> MovieCategories { get; }
    public List<int> TvCategories { get; }
    public Uri Base { get; }
    readonly SiteDefinition definition;
    readonly HttpClient http;
    /// Adresse forcée dans les réglages, et différente de celle de la définition.
    readonly bool forced;
    /// Adresse de repli qui a marché (celle des réglages ne répondant plus) : essayée en premier ensuite.
    Uri? working;
    /// Dernière vérification « la page des derniers ajouts se lit » : distingue « rien pour ce titre »
    /// de « la page ne correspond plus à la définition ».
    (DateTime Date, bool Readable)? layoutCheck;

    /// L'adresse réellement utilisée (celle des réglages, ou une adresse de repli de la définition).
    public string ActiveAddress => (working ?? Base).Host;

    internal static Uri? Normalize(string s)
    {
        var a = s.Trim();
        if (a.Length == 0) return null;
        if (!a.Contains("://")) a = "https://" + a;
        if (!a.EndsWith('/')) a += "/";
        return Uri.TryCreate(a, UriKind.Absolute, out var u) ? u : null;
    }

    /// Adresses à essayer, dans l'ordre : celle qui a marché, celle des réglages, puis celles de la définition.
    internal List<Uri> Candidates
    {
        get
        {
            var output = new List<Uri>();
            foreach (var u in new[] { working, Base }.OfType<Uri>().Concat(definition.Links.Select(Normalize).OfType<Uri>()))
                if (!output.Contains(u)) output.Add(u);
            return [.. output.Take(4)];
        }
    }

    /// `address` : adresse du site (vide = la première de la définition ; les sites publics changent souvent de domaine).
    public SiteIndexer(SiteDefinition definition, string address, List<int>? movieCategories = null, List<int>? tvCategories = null,
                       HttpMessageHandler? handler = null)
    {
        this.definition = definition;
        var given = address.Trim();
        Base = Normalize(given.Length == 0 ? definition.Links.FirstOrDefault() ?? "" : given) ?? new Uri("https://invalid.invalid/");
        forced = given.Length > 0 && Normalize(given) != (definition.Links.FirstOrDefault() is { } l ? Normalize(l) : null);
        MovieCategories = movieCategories is { Count: > 0 } ? movieCategories : TorznabClient.DefaultMovieCategories;
        TvCategories = tvCategories is { Count: > 0 } ? tvCategories : TorznabClient.DefaultTVCategories;
        http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(20) };
        // une page web, lue comme le ferait un navigateur (comme Prowlarr / Jackett)
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "fr-FR,fr;q=0.9,en;q=0.8");
    }

    // recherche

    public async Task<List<TorznabItem>> Search(string query, IEnumerable<int>? categories = null, int limit = 100, int offset = 0)
    {
        if (offset > 0) return [];   // une seule page de résultats
        return [.. Filter(await Run(query), categories).Take(limit)];
    }

    public async Task<List<TorznabItem>> SearchMovie(string title, int? year, int? tmdbId, string? imdbId)
    {
        // les sites cherchent dans le nom : l'année aide, mais un nom sans année ne sortirait pas
        if (year != null)
        {
            var withYear = Filter(await Run($"{title} {year}"), MovieCategories);
            if (withYear.Count > 0) return withYear;
        }
        return Filter(await Run(title), MovieCategories);
    }

    public async Task<List<TorznabItem>> SearchTV(string title, IEnumerable<string>? otherTitles, int? season, int? episode,
                                                  string? imdbId, int? tvdbId = null)
    {
        var tag = season is { } s ? $" S{s:00}" + (episode is { } e ? $"E{e:00}" : "") : "";
        var all = new List<TorznabItem>();
        var ids = new HashSet<string>();
        var seen = new HashSet<string>();
        foreach (var t in new[] { title }.Concat(otherTitles ?? []))
        {
            if (t.Length == 0 || !seen.Add(t.ToLowerInvariant())) continue;
            var found = await Run(t + tag);
            if (found.Count == 0 && tag.Length > 0) found = await Run(t);
            foreach (var it in Filter(found, TvCategories)) if (ids.Add(it.Id)) all.Add(it);
        }
        return all;
    }

    /// Garde les résultats des catégories demandées (même famille : 5070 compte pour 5000) ; sans catégorie, on garde.
    internal static List<TorznabItem> Filter(List<TorznabItem> items, IEnumerable<int>? categories)
    {
        var families = (categories ?? []).Select(c => c / 1000).ToHashSet();
        if (families.Count == 0) return items;
        return [.. items.Where(i => i.Categories.Count == 0 || i.Categories.Any(c => families.Contains(c / 1000)))];
    }

    internal Dictionary<string, string> Values(string keywords, Uri? site = null)
    {
        var v = new Dictionary<string, string>();
        foreach (var (k, d) in definition.Settings) v["Config." + k] = d;
        var kw = SiteFilters.Apply(definition.KeywordsFilters, keywords.Trim());
        v["Keywords"] = kw;
        v["Query.Keywords"] = kw;
        v["Config.sitelink"] = (site ?? working ?? Base).ToString();
        return v;
    }

    /// Une page de résultats lue : les résultats, et le nombre de lignes trouvées par le sélecteur de la définition.
    internal sealed record Page(List<TorznabItem> Items, int Rows);

    async Task<List<TorznabItem>> Run(string keywords)
    {
        if (definition.RequiresLogin) throw SiteIndexerException.NeedsLogin();
        var started = DateTime.UtcNow;
        var failures = new List<(Uri Site, SiteIndexerException Error)>();
        var candidates = Candidates;
        for (var n = 0; n < candidates.Count; n++)
        {
            var site = candidates[n];
            // les adresses de repli : seulement s'il reste du temps (la recherche entière a un délai)
            if (n > 0 && (DateTime.UtcNow - started).TotalSeconds > 12) break;
            try
            {
                var found = await Run(keywords, site);
                if (site != Base || working != null) working = site == Base ? null : site;
                return found;
            }
            catch (SiteIndexerException e) when (e.Why is SiteIndexerException.Reason.Unreachable or SiteIndexerException.Reason.Http
                                                  or SiteIndexerException.Reason.Challenge)
            {
                failures.Add((site, e));
            }
            // une autre erreur vient de la définition elle-même : une autre adresse n'y changera rien
        }
        if (failures.Count == 0) throw SiteIndexerException.Unreachable(Base.Host, "aucune adresse");
        var primary = failures.FirstOrDefault(f => f.Site == Base) is { Error: not null } p ? p : failures[0];
        var others = failures.Where(f => f.Site != primary.Site).Select(f => f.Error.Short).ToList();
        if (failures.Count == 1 && !forced) throw primary.Error;
        throw SiteIndexerException.AllAddressesFailed(primary.Error, forced && primary.Site == Base ? Base.Host : null, others);
    }

    string Method(Dictionary<string, string> v) => SiteTemplate.Render(definition.SearchMethod, v).Trim().ToLowerInvariant();

    async Task<List<TorznabItem>> Run(string keywords, Uri site)
    {
        var v = Values(keywords, site);
        var method = Method(v);
        if (method is not ("get" or "post" or "")) throw SiteIndexerException.UnsupportedMethod(method);
        var post = method == "post";
        // plusieurs pages de recherche (page 2, ou une par catégorie) : les deux premières, sans doublon
        var urls = new List<Uri>();
        foreach (var p in definition.SearchPaths)
        {
            var u = SearchUrl(v, p, site, post);
            if (!urls.Contains(u)) urls.Add(u);
            if (urls.Count == 2) break;
        }
        var all = new List<TorznabItem>();
        var ids = new HashSet<string>();
        for (var n = 0; n < urls.Count; n++)
        {
            if (n > 0 && definition.RequestDelay > 0) await Task.Delay(TimeSpan.FromSeconds(Math.Min(definition.RequestDelay, 3)));
            Page page;
            try { page = ParsePage(await Get(urls[n], post ? FormBody(v) : null), v); }
            catch (Exception) when (n > 0) { break; }
            // rien de lu : soit le site n'a rien pour ce titre, soit sa page ne colle plus à la définition.
            // La page des derniers ajouts tranche (elle a toujours des résultats).
            if (n == 0 && page.Items.Count == 0)
            {
                bool latest;
                if (keywords.Trim().Length == 0) latest = false;
                else
                {
                    try { latest = await LatestReadable(site); }
                    catch (Exception) { latest = true; }
                }
                if (!latest) throw SiteIndexerException.LayoutChanged(site.Host);
            }
            foreach (var it in page.Items) if (ids.Add(it.Id)) all.Add(it);
            if (page.Items.Count == 0) break;
        }
        return all;
    }

    /// Rien trouvé pour un titre : la page des derniers ajouts se lit-elle ? Si non, c'est la page qui a changé,
    /// pas le titre qui manque. Gardé une heure.
    async Task<bool> LatestReadable(Uri site)
    {
        if (layoutCheck is { } c && (DateTime.UtcNow - c.Date).TotalSeconds < 3600) return c.Readable;
        var v = Values("", site);
        var post = Method(v) == "post";
        var page = ParsePage(await Get(SearchUrl(v, definition.SearchPath, site, post), post ? FormBody(v) : null), v);
        var readable = page.Items.Count > 0;
        layoutCheck = (DateTime.UtcNow, readable);
        return readable;
    }

    internal Page ParsePage(string body, Dictionary<string, string> v)
    {
        var rows = 0;
        var items = definition.ResponseJson ? ParseJson(body, v, out rows) : Parse(body, v, out rows);
        return new Page(items, rows);
    }

    internal string FormBody(Dictionary<string, string> v) =>
        string.Join("&", definition.SearchInputs.Where(i => i.Key != "$raw")
            .Select(i => $"{Uri.EscapeDataString(i.Key)}={Uri.EscapeDataString(SiteTemplate.Render(i.Value, v))}"));

    internal Uri SearchUrl(Dictionary<string, string> v, string? template = null, Uri? site = null, bool post = false)
    {
        site ??= working ?? Base;
        // les mots-clés vont dans le chemin : on les encode avant de rendre le modèle
        var pathValues = new Dictionary<string, string>(v);
        foreach (var k in new[] { "Keywords", "Query.Keywords" }) if (v.TryGetValue(k, out var x)) pathValues[k] = Uri.EscapeDataString(x);
        var path = SiteTemplate.Render(template ?? definition.SearchPath, pathValues).TrimStart('/');
        var url = new Uri(site, path);
        // POST : les champs vont dans le corps de la requête, pas dans l'adresse
        var inputs = post ? [] : definition.SearchInputs.Where(i => i.Key != "$raw")
            .Select(i => $"{Uri.EscapeDataString(i.Key)}={Uri.EscapeDataString(SiteTemplate.Render(i.Value, v))}").ToList();
        if (inputs.Count > 0)
            url = new Uri(url + (url.Query.Length > 0 ? "&" : "?") + string.Join("&", inputs));
        return url;
    }

    async Task<string> Get(Uri url, string? form = null)
    {
        HttpResponseMessage resp;
        try
        {
            if (form != null)
                resp = await http.PostAsync(url, new StringContent(form, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"));
            else resp = await http.GetAsync(url);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw SiteIndexerException.Unreachable(url.Host, NetworkReason.Describe(e));
        }
        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync();
            if (IsChallenge(body, resp)) throw SiteIndexerException.Challenge(url.Host);
            if ((int)resp.StatusCode >= 400) throw SiteIndexerException.Http((int)resp.StatusCode, url.Host);
            return body;
        }
    }

    internal static bool IsChallenge(string body, HttpResponseMessage? resp)
    {
        if (resp != null && resp.Headers.TryGetValues("cf-mitigated", out var m) && m.Contains("challenge")) return true;
        var head = body[..Math.Min(body.Length, 4000)].ToLowerInvariant();
        return head.Contains("just a moment...") || head.Contains("cf-chl-") || head.Contains("challenge-platform") || head.Contains("ddos-guard");
    }

    // lecture de la page de résultats

    internal List<TorznabItem> Parse(string html, Dictionary<string, string> values) => Parse(html, values, out _);

    internal List<TorznabItem> Parse(string html, Dictionary<string, string> values, out int rows)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var output = new List<TorznabItem>();
        var found = Css.All(doc, SiteTemplate.Render(definition.RowsSelector, values));
        rows = found.Count;
        foreach (var row in found)
        {
            var v = new Dictionary<string, string>(values);
            var ok = true;
            foreach (var f in definition.Fields)
            {
                if (Field(f, row, v) is not { } value)
                {
                    if (!f.Optional && f.Name is "title" or "download") ok = false;
                    continue;
                }
                v["Result." + f.Name] = value;
            }
            if (ok && Item(v) is { } item) output.Add(item);
        }
        return output;
    }

    static string? Field(SiteDefinition.Field f, IElement row, Dictionary<string, string> values)
    {
        string? raw = null;
        if (f.Cases.Count > 0 && f.Selector is { } csel0)
        {
            var csel = SiteTemplate.Render(csel0, values);
            if (Css.First(row, csel) is not { } el) return Default(f, values);
            // la clé est un sélecteur : il vise l'élément lui-même ou l'un de ses enfants
            raw = f.Cases.FirstOrDefault(c => c.Key == "*" || Css.First(el, c.Key) != null
                                              || Css.All(row, c.Key).Contains(el)).Value;
        }
        else if (f.Selector is { } sel0)
        {
            var sel = SiteTemplate.Render(sel0, values);
            if (Css.First(row, sel) is not { } el) return Default(f, values);
            var copy = (IElement)el.Clone(true);
            if (f.Remove is { } rm) foreach (var r in Css.All(copy, rm)) r.Remove();
            raw = f.Attribute is { } a ? copy.GetAttribute(a) ?? "" : copy.TextContent;
        }
        else if (f.Text is { } t) raw = SiteTemplate.Render(t, values);
        if (raw == null) return Default(f, values);
        // le texte d'un élément garde les retours à la ligne et espaces du HTML : on les réduit, comme un navigateur
        var clean = string.Join(' ', raw.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return SiteFilters.Apply(f.Filters, clean, values).Trim();
    }

    static string? Default(SiteDefinition.Field f, Dictionary<string, string> values) =>
        f.Default is { } d ? SiteTemplate.Render(d, values) : null;

    // lecture d'une réponse JSON (API)

    internal List<TorznabItem> ParseJson(string body, Dictionary<string, string> values) => ParseJson(body, values, out _);

    internal List<TorznabItem> ParseJson(string body, Dictionary<string, string> values, out int count)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(body); } catch (JsonException) { throw TorznabException.NotTorznab(); }
        // « $ » = la racine ; un filtre après (« $:has(…) ») n'est pas géré
        var path = SiteTemplate.Render(definition.RowsSelector, values).Trim();
        if (path.IndexOf(':') is var colon and >= 0) path = path[..colon];
        if (path.StartsWith('$')) path = path[1..];
        if (path.StartsWith('.')) path = path[1..];
        var found = path.Length == 0 ? root : Lookup(path, root);
        var list = found is JsonArray arr ? [.. arr] : found != null ? new List<JsonNode?> { found } : [];
        var rows = new List<(JsonNode? Row, JsonNode? Parent)>();
        foreach (var r in list)
        {
            if (definition.RowsAttribute is { } attr)
            {
                var child = Lookup(attr, r);
                if (definition.RowsMultiple && child is JsonArray children) rows.AddRange(children.Select(c => (c, r)));
                else if (child != null) rows.Add((child, r));
            }
            else rows.Add((r, null));
        }
        count = rows.Count;
        var output = new List<TorznabItem>();
        foreach (var (row, parent) in rows)
        {
            var v = new Dictionary<string, string>(values);
            var ok = true;
            foreach (var f in definition.Fields)
            {
                if (JsonField(f, row, parent, v) is not { } value)
                {
                    if (!f.Optional && f.Name == "title") ok = false;
                    continue;
                }
                v["Result." + f.Name] = value;
            }
            if (!ok || Item(v) is not { } item) continue;
            // l'API d'un grand site répond une ligne factice quand il n'y a rien
            if (item.InfoHash is { } h && h.All(c => c == '0')) { count--; continue; }
            output.Add(item);
        }
        return output;
    }

    static string? JsonField(SiteDefinition.Field f, JsonNode? row, JsonNode? parent, Dictionary<string, string> values)
    {
        string? raw = null;
        if (f.Selector is { } sel0)
        {
            var sel = SiteTemplate.Render(sel0, values);
            var value = sel.StartsWith("..") ? (parent == null ? null : Lookup(sel[2..], parent)) : Lookup(sel, row);
            if (value == null || Text(value) is not { } text) return Default(f, values);
            raw = f.Cases.Count > 0
                ? f.Cases.FirstOrDefault(c => c.Key == text).Value ?? f.Cases.FirstOrDefault(c => c.Key == "*").Value
                : text;
        }
        else if (f.Text is { } t) raw = SiteTemplate.Render(t, values);
        if (raw == null) return Default(f, values);
        return SiteFilters.Apply(f.Filters, raw, values).Trim();
    }

    /// « data.movies », « torrents.0.hash »…
    internal static JsonNode? Lookup(string path, JsonNode? obj)
    {
        var cur = obj;
        foreach (var key in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var k = key.Replace("[", "").Replace("]", "");
            if (cur is JsonObject d) cur = d[k];
            else if (cur is JsonArray a && int.TryParse(k, out var i) && i >= 0 && i < a.Count) cur = a[i];
            else return null;
        }
        return cur;
    }

    static string? Text(JsonNode v)
    {
        if (v is not JsonValue jv) return null;
        return jv.GetValueKind() switch
        {
            JsonValueKind.String => jv.GetValue<string>(),
            JsonValueKind.Number => jv.ToJsonString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    static readonly string[] PublicTrackers =
    [
        "udp://tracker.opentrackr.org:1337/announce", "udp://open.demonii.com:1337/announce",
        "udp://tracker.torrent.eu.org:451/announce", "udp://exodus.desync.com:6969/announce",
    ];

    /// API qui ne donne que l'empreinte : on fabrique le magnet (comme Prowlarr), avec quelques trackers publics.
    public static string Magnet(string hash, string name) =>
        $"magnet:?xt=urn:btih:{hash.ToLowerInvariant()}&dn={Uri.EscapeDataString(name)}"
        + string.Concat(PublicTrackers.Select(tr => "&tr=" + Uri.EscapeDataString(tr)));

    string? Absolute(string? s, string? site = null)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s.StartsWith("magnet:")) return s;
        var b = site != null && Uri.TryCreate(site, UriKind.Absolute, out var sb) ? sb : working ?? Base;
        return Uri.TryCreate(b, s, out var u) ? u.ToString() : null;
    }

    TorznabItem? Item(Dictionary<string, string> v)
    {
        string? R(string k) => v.TryGetValue("Result." + k, out var x) && x.Length > 0 ? x : null;
        if (R("title") is not { } title) return null;
        v.TryGetValue("Config.sitelink", out var siteLink);
        var download = Absolute(R("download") ?? R("magnet"), siteLink);
        var details = Absolute(R("details") ?? R("comments"), siteLink);
        if (download == null && details == null) return null;
        var cats = new List<int>();
        if (R("category") is { } c)
            foreach (var part in c.Split(','))
                if (definition.CategoryMap.TryGetValue(part, out var n) || int.TryParse(part, out n)) cats.Add(n);
        if (R("categorydesc") is { } d && Newznab.Category(d) is { } dn) cats.Add(dn);
        var it = new TorznabItem
        {
            Title = title, Guid = download ?? details ?? title, Size = R("size") is { } sz ? SiteFilters.Size(sz) : 0,
            Categories = cats, DetailsUrl = details,
            Seeders = R("seeders") is { } se ? SiteFilters.Int(se) : null,
            Leechers = R("leechers") is { } le ? SiteFilters.Int(le) : null,
            Grabs = R("grabs") is { } gr ? SiteFilters.Int(gr) : null,
            Published = R("date") is { } dt ? SiteFilters.Date(dt) : null,
            ImdbId = R("imdb") ?? R("imdbid"),
            DownloadFactor = R("downloadvolumefactor") is { } f && double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv) ? fv : null,
        };
        if (download != null && download.StartsWith("magnet:")) it.Magnet = download; else it.Link = download;
        if (it.Magnet == null && (it.Link == null || it.Link == details) && R("infohash") is { Length: 40 or 32 } ih)
        {
            it.Magnet = Magnet(ih, title);
            it.Link = null;
        }
        it.InfoHash = R("infohash")?.ToLowerInvariant() ?? (it.Magnet is { } mg ? TorrentPayloadExt.InfoHashOfMagnet(mg) : null);
        if (it.Seeders is { } s && it.Leechers is { } l) it.Peers = s + l;
        return it;
    }

    // téléchargement

    public async Task<TorrentPayload> FetchTorrent(TorznabItem item)
    {
        if (item.Magnet is { } m) return new TorrentPayload.MagnetLink(m);
        var link = item.Link ?? item.DetailsUrl;
        if (link == null || !Uri.TryCreate(link, UriKind.Absolute, out var url)) throw TorznabException.NoDownload();
        // la plupart des sites publics : le lien de la liste mène à la page du torrent, où est le magnet
        if (definition.DownloadSelectors.Count > 0)
        {
            var doc = new HtmlParser().ParseDocument(await Get(url));
            var v = Values("");
            foreach (var s in definition.DownloadSelectors)
            {
                if (Css.First(doc, SiteTemplate.Render(s.Css, v)) is not { } el) continue;
                var raw = SiteFilters.Apply(s.Filters, s.Attribute is { } a ? el.GetAttribute(a) ?? "" : el.TextContent).Trim();
                if (raw.Length == 0) continue;
                if (raw.StartsWith("magnet:")) return new TorrentPayload.MagnetLink(raw);
                if (Uri.TryCreate(url, raw, out var found)) return await TorrentFile(found, item.Title);
            }
            throw SiteIndexerException.NoMagnet();
        }
        return await TorrentFile(url, item.Title);
    }

    async Task<TorrentPayload> TorrentFile(Uri url, string name)
    {
        byte[] data;
        try
        {
            using var resp = await http.GetAsync(url);
            if ((int)resp.StatusCode >= 400) throw SiteIndexerException.NoMagnet();
            data = await resp.Content.ReadAsByteArrayAsync();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw SiteIndexerException.Unreachable(url.Host, NetworkReason.Describe(e));
        }
        if (data.Length == 0 || data[0] != (byte)'d') throw SiteIndexerException.NoMagnet();
        var safe = string.Join("_", name.Split(['/', '\\', ':']));
        return new TorrentPayload.File(data, safe + ".torrent");
    }
}

/// Sélecteurs CSS des définitions : « :contains(texte) » (jQuery, courant chez Cardigann) est lu à part, AngleSharp ne le
/// connaissant pas ; un sélecteur illisible ne trouve rien au lieu de faire échouer toute la recherche.
static class Css
{
    static readonly System.Text.RegularExpressions.Regex Contains = new(@":contains\((?:""([^""]*)""|'([^']*)'|([^)]*))\)");

    public static List<IElement> All(IParentNode node, string selector)
    {
        var texts = new List<string>();
        var plain = Contains.Replace(selector, m =>
        {
            texts.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
            return "";
        });
        try
        {
            var found = node.QuerySelectorAll(plain).AsEnumerable();
            foreach (var text in texts) found = found.Where(e => e.TextContent.Contains(text, StringComparison.Ordinal));
            return [.. found];
        }
        catch (DomException) { return []; }
    }

    public static IElement? First(IParentNode node, string selector) => All(node, selector).FirstOrDefault();
}
