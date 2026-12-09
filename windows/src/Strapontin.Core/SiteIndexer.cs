using System.Globalization;
using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Strapontin.Core;

public sealed class SiteIndexerException(string message, SiteIndexerException.Reason reason) : Exception(message)
{
    public enum Reason { NeedsLogin, UnsupportedMethod, Unreachable, Http, Challenge, NoMagnet }
    public Reason Why { get; } = reason;

    public static SiteIndexerException NeedsLogin() => new("Ce site demande un compte : seuls les sites publics sont gérés comme source « site ».", Reason.NeedsLogin);
    public static SiteIndexerException UnsupportedMethod() => new("Ce site cherche par formulaire (POST) : pas encore géré.", Reason.UnsupportedMethod);
    public static SiteIndexerException Unreachable(string h) => new($"Site injoignable ({h}). L'adresse a peut-être changé : mets la nouvelle dans les réglages.", Reason.Unreachable);
    public static SiteIndexerException Http(int c) => new($"Le site a répondu {c}. L'adresse a peut-être changé.", Reason.Http);
    public static SiteIndexerException Challenge(string h) => new($"{h} affiche une vérification anti-robot : il ne peut pas être lu automatiquement pour l'instant.", Reason.Challenge);
    public static SiteIndexerException NoMagnet() => new("Lien de téléchargement introuvable sur la page du torrent.", Reason.NoMagnet);
}

/// Source « site » : un site public lu d'après sa définition Cardigann (voir SiteDefinition). Même moteur que sur Mac.
public sealed class SiteIndexer : IIndexerSource
{
    public List<int> MovieCategories { get; }
    public List<int> TvCategories { get; }
    public Uri Base { get; }
    readonly SiteDefinition definition;
    readonly HttpClient http;

    /// `address` : adresse du site (vide = la première de la définition ; les sites publics changent souvent de domaine).
    public SiteIndexer(SiteDefinition definition, string address, List<int>? movieCategories = null, List<int>? tvCategories = null,
                       HttpMessageHandler? handler = null)
    {
        this.definition = definition;
        var a = address.Trim();
        if (a.Length == 0) a = definition.Links.FirstOrDefault() ?? "";
        if (!a.Contains("://")) a = "https://" + a;
        if (!a.EndsWith('/')) a += "/";
        Base = Uri.TryCreate(a, UriKind.Absolute, out var u) ? u : new Uri("https://invalid.invalid/");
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

    internal Dictionary<string, string> Values(string keywords)
    {
        var v = new Dictionary<string, string>();
        foreach (var (k, d) in definition.Settings) v["Config." + k] = d;
        var kw = SiteFilters.Apply(definition.KeywordsFilters, keywords.Trim());
        v["Keywords"] = kw;
        v["Query.Keywords"] = kw;
        return v;
    }

    async Task<List<TorznabItem>> Run(string keywords)
    {
        if (definition.RequiresLogin) throw SiteIndexerException.NeedsLogin();
        if (definition.SearchMethod != "get") throw SiteIndexerException.UnsupportedMethod();
        var v = Values(keywords);
        return Parse(await Get(SearchUrl(v)), v);
    }

    internal Uri SearchUrl(Dictionary<string, string> v)
    {
        // les mots-clés vont dans le chemin : on les encode avant de rendre le modèle
        var pathValues = new Dictionary<string, string>(v);
        foreach (var k in new[] { "Keywords", "Query.Keywords" }) if (v.TryGetValue(k, out var x)) pathValues[k] = Uri.EscapeDataString(x);
        var path = SiteTemplate.Render(definition.SearchPath, pathValues).TrimStart('/');
        var url = new Uri(Base, path);
        var inputs = definition.SearchInputs.Where(i => i.Key != "$raw")
            .Select(i => $"{Uri.EscapeDataString(i.Key)}={Uri.EscapeDataString(SiteTemplate.Render(i.Value, v))}").ToList();
        if (inputs.Count > 0)
            url = new Uri(url + (url.Query.Length > 0 ? "&" : "?") + string.Join("&", inputs));
        return url;
    }

    async Task<string> Get(Uri url)
    {
        HttpResponseMessage resp;
        try { resp = await http.GetAsync(url); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw SiteIndexerException.Unreachable(url.Host); }
        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync();
            if (IsChallenge(body, resp)) throw SiteIndexerException.Challenge(url.Host);
            if ((int)resp.StatusCode >= 400) throw SiteIndexerException.Http((int)resp.StatusCode);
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

    internal List<TorznabItem> Parse(string html, Dictionary<string, string> values)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var output = new List<TorznabItem>();
        foreach (var row in doc.QuerySelectorAll(definition.RowsSelector))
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
        if (f.Cases.Count > 0 && f.Selector is { } csel)
        {
            if (row.QuerySelector(csel) is not { } el) return f.Default;
            // la clé est un sélecteur : il vise l'élément lui-même ou l'un de ses enfants
            raw = f.Cases.FirstOrDefault(c => c.Key == "*" || el.QuerySelector(c.Key) != null
                                              || row.QuerySelectorAll(c.Key).Contains(el)).Value;
        }
        else if (f.Selector is { } sel)
        {
            if (row.QuerySelector(sel) is not { } el) return f.Default;
            var copy = (IElement)el.Clone(true);
            if (f.Remove is { } rm) foreach (var r in copy.QuerySelectorAll(rm).ToList()) r.Remove();
            raw = f.Attribute is { } a ? copy.GetAttribute(a) ?? "" : copy.TextContent;
        }
        else if (f.Text is { } t) raw = SiteTemplate.Render(t, values);
        if (raw == null) return f.Default;
        // le texte d'un élément garde les retours à la ligne et espaces du HTML : on les réduit, comme un navigateur
        var clean = string.Join(' ', raw.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return SiteFilters.Apply(f.Filters, clean, values).Trim();
    }

    string? Absolute(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s.StartsWith("magnet:")) return s;
        return Uri.TryCreate(Base, s, out var u) ? u.ToString() : null;
    }

    TorznabItem? Item(Dictionary<string, string> v)
    {
        string? R(string k) => v.TryGetValue("Result." + k, out var x) && x.Length > 0 ? x : null;
        if (R("title") is not { } title) return null;
        var download = Absolute(R("download") ?? R("magnet"));
        var details = Absolute(R("details") ?? R("comments"));
        if (download == null && details == null) return null;
        var cats = new List<int>();
        if (R("category") is { } c)
            foreach (var part in c.Split(','))
                if (definition.CategoryMap.TryGetValue(part, out var n) || int.TryParse(part, out n)) cats.Add(n);
        if (R("categorydesc") is { } d && Newznab.Category(d) is { } dn) cats.Add(dn);
        var it = new TorznabItem
        {
            Title = title, Guid = details ?? download ?? title, Size = R("size") is { } sz ? SiteFilters.Size(sz) : 0,
            Categories = cats, DetailsUrl = details,
            Seeders = R("seeders") is { } se ? SiteFilters.Int(se) : null,
            Leechers = R("leechers") is { } le ? SiteFilters.Int(le) : null,
            Grabs = R("grabs") is { } gr ? SiteFilters.Int(gr) : null,
            Published = R("date") is { } dt ? SiteFilters.Date(dt) : null,
            ImdbId = R("imdb") ?? R("imdbid"),
            DownloadFactor = R("downloadvolumefactor") is { } f && double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv) ? fv : null,
        };
        if (download != null && download.StartsWith("magnet:")) it.Magnet = download; else it.Link = download;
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
            foreach (var s in definition.DownloadSelectors)
            {
                if (doc.QuerySelector(s.Css) is not { } el) continue;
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
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw SiteIndexerException.Unreachable(url.Host); }
        if (data.Length == 0 || data[0] != (byte)'d') throw SiteIndexerException.NoMagnet();
        var safe = string.Join("_", name.Split(['/', '\\', ':']));
        return new TorrentPayload.File(data, safe + ".torrent");
    }
}
