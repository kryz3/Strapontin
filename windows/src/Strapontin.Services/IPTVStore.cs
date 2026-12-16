using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Strapontin.Core;

namespace Strapontin.Services;

/// Une playlist IPTV configurée par l'utilisateur. Adresses et identifiants restent sur cet ordinateur (dossier de
/// l'app), jamais dans le dépôt ni dans les journaux.
public sealed record IPTVPlaylist
{
    public string Id { get; init; } = Guid.NewGuid().ToString().ToUpperInvariant();
    public string Name { get; init; } = "";
    /// Adresse http(s) ou chemin d'un fichier .m3u / .m3u8.
    public string Source { get; init; } = "";
    /// Guide XMLTV (facultatif ; sinon celui annoncé par la playlist).
    public string Guide { get; init; } = "";
    public string UserAgent { get; init; } = "";
    public string Referer { get; init; } = "";
    /// Rafraîchissement automatique (heures).
    public int RefreshHours { get; init; } = 12;
}

/// Une lecture en streaming, pour l'historique et la reprise.
public sealed record StreamRecord
{
    public string Key { get; init; } = "";
    public string? MediaKey { get; init; }
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    /// Secondes depuis 1970.
    public double Date { get; set; }
    public string Id => Key;
}

/// Erreur HTTP d'un serveur IPTV (code seulement : jamais l'adresse).
public sealed class IPTVHttpException(int code) : Exception($"le serveur a répondu {code}")
{
    public int Code { get; } = code;
}

/// Les chaînes, l'index des films et séries, le guide, les favoris et la reprise de lecture.
///
/// Chargement progressif, sans jamais figer l'interface : les chaînes d'abord (depuis le cache disque, puis l'API
/// Xtream si elles ont plus d'un jour), puis en fond l'index léger des films et séries. Une playlist sans API Xtream
/// est lue en entier, une fois par jour au plus.
public sealed class IPTVStore : Observable
{
    public static IPTVStore Shared { get; } = new();

    List<IPTVPlaylist> playlists = [];
    List<IPTVEntry> channels = [];
    ProgramGuide guide = new();
    bool loading, vodLoading;
    string? error;
    List<string> favorites = [], recents = [];
    Dictionary<string, double[]> progress = [];
    VODLookup vodLookup = new();
    readonly Dictionary<string, List<VODEpisode>> episodes = [];
    readonly Dictionary<string, List<ProgramGuide.Program>> shortEPG = [];
    List<StreamRecord> streams = [];

    public IReadOnlyList<IPTVPlaylist> Playlists => playlists;
    public IReadOnlyList<IPTVEntry> Channels => channels;
    public ProgramGuide Guide => guide;
    public bool Loading { get => loading; private set => Set(ref loading, value); }
    public string? Error { get => error; set => Set(ref error, value); }
    public IReadOnlyList<string> Favorites => favorites;
    public IReadOnlyList<string> Recents => recents;
    /// Reprise des films et épisodes à la demande : clé → (position, durée, date).
    public IReadOnlyDictionary<string, double[]> Progress => progress;
    /// Recherche des chaînes : index préparé en tâche de fond.
    public IPTVSearchIndex ChannelIndex { get; private set; } = new([]);
    /// Films et séries : index léger (titre normalisé, année, id TMDb) pour la recherche depuis une fiche.
    public VODLookup VodLookup { get => vodLookup; private set => Set(ref vodLookup, value); }
    public bool VodLoading { get => vodLoading; private set => Set(ref vodLoading, value); }
    /// Épisodes déjà demandés (séries Xtream), par référence.
    public IReadOnlyDictionary<string, List<VODEpisode>> Episodes => episodes;
    /// Lectures en streaming (films et épisodes IPTV), les plus récentes d'abord : historique commun.
    public IReadOnlyList<StreamRecord> Streams => streams;

    public bool Configured => playlists.Count > 0;

    // MARK: chaînes regroupées

    Dictionary<string, List<ChannelVariant>> variants = [];
    Dictionary<string, string> groupOf = [];
    Dictionary<string, IPTVEntry> channelByID = [];
    /// Entrées telles que la playlist les écrit (pour l'export des noms).
    List<IPTVEntry> rawChannels = [];
    /// Nom de rangée de chaque chaîne (« EU | FRANCE SPORTS » → « Sports »), calculé une fois.
    public IReadOnlyDictionary<string, string> GroupTitle => groupTitle;
    Dictionary<string, string> groupTitle = [];
    readonly Dictionary<string, List<(string Title, List<IPTVEntry> Channels)>> rowsCache = [];
    readonly Dictionary<string, string> qualityChoice = Defaults.Get<Dictionary<string, string>>("iptvQuality") ?? [];

    public List<ChannelVariant> Variants(IPTVEntry e) => variants.GetValueOrDefault(e.Id) ?? [];

    /// La variante à ouvrir : celle choisie pour cette chaîne, sinon la meilleure.
    public ChannelVariant? PreferredVariant(IPTVEntry e)
    {
        var v = Variants(e);
        return v.FirstOrDefault(x => x.Id == qualityChoice.GetValueOrDefault(e.Id)) ?? v.FirstOrDefault();
    }

    public void ChooseQuality(string variantID, IPTVEntry e)
    {
        qualityChoice[e.Id] = variantID;
        Defaults.Set("iptvQuality", qualityChoice);
    }

    /// Rangées d'« En direct » pour le pays choisi : (titre, chaînes), dans l'ordre de la playlist.
    public List<(string Title, List<IPTVEntry> Channels)> LiveRows()
    {
        var key = country ?? "*";
        if (rowsCache.TryGetValue(key, out var r)) return r;
        var order = new List<string>();
        var rows = new Dictionary<string, List<IPTVEntry>>();
        foreach (var c in channels.Where(InCountry))
        {
            var t = groupTitle.GetValueOrDefault(c.Id) ?? c.Group;
            if (!rows.TryGetValue(t, out var l)) { rows[t] = l = []; order.Add(t); }
            l.Add(c);
        }
        var outp = order.Select(t => (t, rows[t])).ToList();
        rowsCache[key] = outp;
        return outp;
    }

    // MARK: pays

    public sealed record CountryCount(string Code, int Count)
    {
        public string Id => Code;
        public string Label => Code.Length == 0 ? "Autres" : IPTVCountry.Label(Code);
        public string Flag => Code.Length == 0 ? "🌐" : IPTVCountry.Flag(Code);
    }

    List<CountryCount> channelCountries = [];
    Dictionary<string, string> countryOfChannel = [];
    string? country;
    List<string> favoriteCountries = Defaults.Get<List<string>>("iptvFavoriteCountries") ?? [];

    /// Pays présents, avec leur nombre de chaînes ; « » = sans pays reconnu.
    public IReadOnlyList<CountryCount> ChannelCountries { get => channelCountries; private set { channelCountries = [.. value]; Raise(); } }
    /// Pays choisi dans « En direct » (nil = tous).
    public string? Country
    {
        get => country;
        set { if (Set(ref country, value)) Defaults.Set("iptvCountry", value ?? "*"); }
    }
    public IReadOnlyList<string> FavoriteCountries => favoriteCountries;

    public string CountryCode(IPTVEntry e) => countryOfChannel.GetValueOrDefault(e.Id) ?? "";
    public bool InCountry(IPTVEntry e) => country == null || CountryCode(e) == country;

    public void ToggleFavoriteCountry(string code)
    {
        if (!favoriteCountries.Remove(code)) favoriteCountries.Add(code);
        Defaults.Set("iptvFavoriteCountries", favoriteCountries);
        ChannelCountries = Ordered(channelCountries);
        Raise(nameof(FavoriteCountries));
    }

    /// Pays favoris d'abord, puis par nombre de chaînes ; « Autres » à la fin.
    List<CountryCount> Ordered(IEnumerable<CountryCount> list)
    {
        var fav = favoriteCountries;
        int Fav(CountryCount c) => fav.IndexOf(c.Code) is var i and >= 0 ? i : int.MaxValue;
        return list.OrderBy(Fav).ThenBy(c => c.Code.Length == 0).ThenByDescending(c => c.Count)
            .ThenBy(c => c.Label, StringComparer.CurrentCulture).ToList();
    }

    /// Choix de départ : celui d'avant, sinon la France si la playlist en a.
    void RestoreCountry()
    {
        var saved = Defaults.Get<string>("iptvCountry");
        var codes = channelCountries.Select(c => c.Code).ToHashSet();
        if (saved == "*") Country = null;
        else if (saved != null && codes.Contains(saved)) Country = saved;
        else if (saved == null && codes.Contains("FR")) Country = "FR";
        else if (country is { } c && !codes.Contains(c)) Country = null;
    }

    readonly string dir = AppPaths.Data;
    readonly string cacheDir = AppPaths.Cache("IPTV");
    string ConfigPath => Path.Combine(dir, "iptv.json");
    string StatePath => Path.Combine(dir, "iptv-state.json");

    sealed class State
    {
        public List<string> Favorites { get; set; } = [];
        public List<string> Recents { get; set; } = [];
        public Dictionary<string, double[]> Progress { get; set; } = [];
        public List<StreamRecord>? Streams { get; set; }
    }

    sealed class LiveCache
    {
        public double Date { get; set; }
        public List<IPTVEntry> Entries { get; set; } = [];
        public string? GuideURL { get; set; }
    }

    sealed class VODCache
    {
        public double Date { get; set; }
        public List<VODRef> Refs { get; set; } = [];
    }

    IPTVStore()
    {
        Directory.CreateDirectory(cacheDir);
        if (Json.Load<List<IPTVPlaylist>>(ConfigPath) is { } p) playlists = p;
        if (Json.Load<State>(StatePath) is { } s)
        {
            favorites = s.Favorites; recents = s.Recents; progress = s.Progress; streams = s.Streams ?? [];
        }
    }

    public void NoteStream(StreamRecord r)
    {
        streams.RemoveAll(x => x.Key == r.Key);
        streams.Insert(0, r);
        if (streams.Count > 200) streams.RemoveRange(200, streams.Count - 200);
        SaveState();
        Raise(nameof(Streams));
    }

    // MARK: playlists

    public void Save(List<IPTVPlaylist> list)
    {
        playlists = list;
        Raise(nameof(Playlists));
        Raise(nameof(Configured));
        try { Json.Save(ConfigPath, list); Private(ConfigPath); } catch (IOException) { }
        _ = Reload(force: true);
    }

    static void Private(string path)
    {
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (IOException) { }
    }

    void SaveState()
    {
        var s = new State { Favorites = favorites, Recents = recents.Take(30).ToList(), Progress = progress, Streams = streams };
        try { Json.Save(StatePath, s); Private(StatePath); } catch (IOException) { }
    }

    /// Au lancement : le cache tout de suite, puis un rafraîchissement en fond si une playlist est trop ancienne.
    public void Start()
    {
        if (!Configured) return;
        _ = Reload(force: false);
    }

    string CacheFile(IPTVPlaylist p, string part) => Path.Combine(cacheDir, $"{p.Id}-{part}.json");

    static bool Stale(double date, IPTVPlaylist p) => Clock.Now - date > Math.Max(6, p.RefreshHours) * 3600.0;

    static void Write<T>(T value, string path)
    {
        try { Json.Save(path, value); Private(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static Task<T?> Read<T>(string path) where T : class => Task.Run(() => Json.Load<T>(path));

    public async Task Reload(bool force)
    {
        if (playlists.Count == 0) { await ApplyChannels([]); VodLookup = new VODLookup(); return; }
        Loading = true;
        Error = null;
        var t0 = Perf.Now;
        var lists = playlists.ToList();

        // 1. les chaînes, du cache disque, tout de suite
        var live = new Dictionary<string, LiveCache>();
        foreach (var p in lists) if (await Read<LiveCache>(CacheFile(p, "live")) is { } c) live[p.Id] = c;
        await UiThread.Switch();
        if (live.Values.Any(c => c.Entries.Count > 0))
        {
            await ApplyChannels(lists.SelectMany(p => live.GetValueOrDefault(p.Id)?.Entries ?? []).ToList());
            Perf.Log($"iptv : chaînes du cache ({channels.Count})", t0);
        }
        // 2. les chaînes à jour (API Xtream, ou playlist complète une fois par jour)
        var m3uVOD = new Dictionary<string, List<VODRef>>();
        var fetched = false;
        foreach (var p in lists)
        {
            if (!force && live.TryGetValue(p.Id, out var cached) && !Stale(cached.Date, p)) continue;
            try
            {
                var r = await FetchLive(p);
                await UiThread.Switch();
                live[p.Id] = new LiveCache { Date = Clock.Now, Entries = r.Entries, GuideURL = r.GuideURL };
                fetched = true;
                Write(live[p.Id], CacheFile(p, "live"));
                if (r.Vod is { } v) { m3uVOD[p.Id] = v; Write(new VODCache { Date = Clock.Now, Refs = v }, CacheFile(p, "vod")); }
            }
            catch (Exception e)
            {
                // pas de journal avec l'adresse : seulement le nom de la playlist. Un compte expiré ou suspendu
                // est dit tel quel, plutôt qu'une erreur réseau.
                string? why = null;
                if (XtreamAccount.FromPlaylistUrl(p.Source) is { } account) why = await AccountProblem(account, p);
                await UiThread.Switch();
                Error = $"« {p.Name} » : {why ?? Explain(e)}"
                    + (live.ContainsKey(p.Id) ? " En attendant, la dernière liste chargée reste utilisable." : "");
            }
        }
        if (fetched || channels.Count == 0) await ApplyChannels(lists.SelectMany(p => live.GetValueOrDefault(p.Id)?.Entries ?? []).ToList());
        Loading = false;
        Perf.Log($"iptv : {rawChannels.Count} entrées → {channels.Count} chaînes", t0);
        var guides = lists.Select(p => p.Guide.Length == 0 ? live.GetValueOrDefault(p.Id)?.GuideURL : p.Guide).OfType<string>().ToList();
        // 3. en fond : l'index des films et séries, puis le guide
        _ = LoadVOD(force, m3uVOD);
        if (guides.Count > 0) await LoadGuide(guides[0], lists.FirstOrDefault());
    }

    sealed record Prepared(ChannelGrouping.Result Grouped, IPTVSearchIndex Index, Dictionary<string, string> CountryOf,
                           List<CountryCount> Counts, Dictionary<string, string> Titles);

    /// Les chaînes à l'écran : regroupées (variantes), pays, rangées, index de recherche, tout hors du fil de l'interface.
    async Task ApplyChannels(List<IPTVEntry> all)
    {
        rawChannels = all;
        var prepared = await Task.Run(() =>
        {
            var grouped = ChannelGrouping.Group(all);
            var cc = new Dictionary<string, string>();
            var cn = new Dictionary<string, int>();
            var titles = new Dictionary<string, string>();
            foreach (var e in grouped.Channels)
            {
                var c = e.Country ?? IPTVCountry.Detect(null, e.Group, e.Name, e.TvgId) ?? "";
                cc[e.Id] = c;
                cn[c] = cn.GetValueOrDefault(c) + 1;
                titles[e.Id] = IPTVCountry.GroupTitle(e.Group);
            }
            return new Prepared(grouped, new IPTVSearchIndex(grouped.Channels, channelNames: true), cc,
                                cn.Select(kv => new CountryCount(kv.Key, kv.Value)).ToList(), titles);
        });
        await UiThread.Switch();
        variants = prepared.Grouped.Variants;
        groupOf = prepared.Grouped.GroupOf;
        channelByID = [];
        foreach (var c in prepared.Grouped.Channels) channelByID.TryAdd(c.Id, c);
        countryOfChannel = prepared.CountryOf;
        groupTitle = prepared.Titles;
        ChannelIndex = prepared.Index;
        rowsCache.Clear();
        // un seul « Autres » sans aucun pays reconnu : pas de barre de pays
        ChannelCountries = prepared.Counts.Any(c => c.Code.Length > 0) ? Ordered(prepared.Counts) : [];
        channels = prepared.Grouped.Channels;
        MigrateIDs();
        RestoreCountry();
        Raise(nameof(Channels));
    }

    /// L'index des films et séries : du cache, puis à jour une fois par jour (API Xtream), en fond.
    async Task LoadVOD(bool force, Dictionary<string, List<VODRef>> fresh)
    {
        VodLoading = true;
        try
        {
            var t0 = Perf.Now;
            var refs = new Dictionary<string, List<VODRef>>(fresh);
            var stale = new List<IPTVPlaylist>();
            foreach (var p in playlists.ToList())
            {
                if (refs.ContainsKey(p.Id)) continue;
                var c = await Read<VODCache>(CacheFile(p, "vod"));
                if (c != null) refs[p.Id] = c.Refs;
                if (force || c == null || Stale(c.Date, p)) stale.Add(p);
            }
            var lookup = await Task.Run(() => new VODLookup(refs.Values.SelectMany(x => x).ToList()));
            await UiThread.Switch();
            VodLookup = lookup;
            Perf.Log($"iptv : index films/séries du cache ({lookup.Count})", t0);
            foreach (var p in stale)
            {
                if (XtreamAccount.FromPlaylistUrl(p.Source) is not { } account) continue;   // sans API : déjà lu avec les chaînes
                try
                {
                    var v = await FetchVOD(account, p);
                    refs[p.Id] = v;
                    Write(new VODCache { Date = Clock.Now, Refs = v }, CacheFile(p, "vod"));
                }
                catch (Exception) { }
            }
            if (stale.Count > 0)
            {
                lookup = await Task.Run(() => new VODLookup(refs.Values.SelectMany(x => x).ToList()));
                await UiThread.Switch();
                VodLookup = lookup;
                Perf.Log($"iptv : index films/séries à jour ({lookup.Count})", t0);
            }
        }
        finally
        {
            await UiThread.Switch();
            VodLoading = false;
        }
    }

    sealed record LiveResult(List<IPTVEntry> Entries, string? GuideURL, List<VODRef>? Vod);

    /// Les chaînes : API Xtream (légère : chaînes seules), sinon la playlist complète (chaînes + films et séries).
    static async Task<LiveResult> FetchLive(IPTVPlaylist p)
    {
        if (XtreamAccount.FromPlaylistUrl(p.Source) is { } account)
        {
            var cats = Text(account.Api("get_live_categories"), p);
            var str = Text(account.Api("get_live_streams"), p);
            await Task.WhenAll(cats, str);
            var entries = await Task.Run(() => XtreamParser.LiveChannels(str.Result, account, XtreamParser.Categories(cats.Result), p.Id));
            if (entries.Count > 0) return new LiveResult(entries, null, null);
        }
        var text = await Load(p.Source, p);
        return await Task.Run(() =>
        {
            var parsed = M3UParser.Parse(text, p.Id);
            var live = new List<IPTVEntry>();
            var vod = new List<VODRef>();
            foreach (var e in parsed.Entries)
            {
                if (e.Kind == IPTVKind.Live) { live.Add(e); continue; }
                var ep = e.Kind == IPTVKind.Series ? VODMatch.Episode(e.Name) : null;
                vod.Add(new VODRef(e.Id, e.Kind, e.Name, url: e.Url, season: ep?.Season, episode: ep?.Episode, poster: e.Logo));
            }
            return new LiveResult(live, parsed.GuideUrl, vod);
        });
    }

    /// Films et séries d'un compte Xtream, catégorie par catégorie : chaque réponse est petite, lue puis libérée tout
    /// de suite (la liste complète d'un coup faisait monter l'app à plus d'un Go). Sans catégories : la liste entière.
    static async Task<List<VODRef>> FetchVOD(XtreamAccount account, IPTVPlaylist p)
    {
        var outp = new List<VODRef>();
        foreach (var (kind, catAction, listAction) in new[] { (IPTVKind.Movie, "get_vod_categories", "get_vod_streams"),
                                                              (IPTVKind.Series, "get_series_categories", "get_series") })
        {
            var cats = XtreamParser.Categories(await Text(account.Api(catAction), p)).Keys.ToList();
            if (cats.Count == 0)
            {
                var d = await Text(account.Api(listAction), p);
                outp.AddRange(await Task.Run(() => XtreamParser.VodRefs(d, kind)));
                continue;
            }
            foreach (var c in cats)
            {
                string d;
                try { d = await Text(account.Api(listAction, new() { ["category_id"] = c }), p); } catch (Exception) { continue; }
                outp.AddRange(await Task.Run(() => XtreamParser.VodRefs(d, kind)));
            }
        }
        // un même titre peut être rangé dans plusieurs catégories
        var seen = new HashSet<string>();
        return outp.Where(r => seen.Add(r.Id)).ToList();
    }

    static async Task<string> Load(string source, IPTVPlaylist p)
    {
        if (source.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return await Text(source, p);
        return await File.ReadAllTextAsync(ExpandHome(source));
    }

    static string ExpandHome(string path) =>
        path.StartsWith('~') ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..] : path;

    /// Une erreur réseau en clair : injoignable (réseau qui bloque, serveur éteint), accès refusé, panne du serveur.
    public static string Explain(Exception error)
    {
        switch (error)
        {
            case IPTVHttpException h:
                return h.Code switch
                {
                    401 or 403 => "accès refusé par le serveur (identifiants, abonnement expiré, ou réseau bloqué).",
                    404 => "adresse introuvable sur le serveur.",
                    >= 500 and <= 599 => $"le serveur de streaming a un problème ({h.Code}). Réessaie plus tard.",
                    _ => $"le serveur a répondu {h.Code}.",
                };
            case TaskCanceledException or TimeoutException:
                return "serveur injoignable depuis ce réseau (bloqué par la connexion, ou serveur hors ligne). Réessaie plus tard ou sur une autre connexion.";
            case HttpRequestException r when r.InnerException is System.Security.Authentication.AuthenticationException:
                return "connexion non sécurisée refusée (certificat ou http). Mets à jour Strapontin, ou essaie l'adresse en https.";
            case HttpRequestException r when r.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                                              or HttpRequestError.SecureConnectionError:
                return "serveur injoignable depuis ce réseau (bloqué par la connexion, ou serveur hors ligne). Réessaie plus tard ou sur une autre connexion.";
            case HttpRequestException r when r.HttpRequestError is HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded:
                return "le serveur a répondu quelque chose d'illisible (identifiants refusés ou abonnement expiré ?).";
            case UriFormatException or InvalidOperationException or ArgumentException:
                return "adresse invalide : vérifie le serveur saisi.";
            case HttpRequestException:
                return "chargement impossible (erreur réseau).";
            case FileNotFoundException or DirectoryNotFoundException:
                return "fichier introuvable.";
            default:
                return error.Message;
        }
    }

    /// L'état du compte Xtream (expiré, suspendu, connexions pleines…) en clair ; null s'il est utilisable ou injoignable.
    public static async Task<string?> AccountProblem(XtreamAccount account, IPTVPlaylist? p, bool countConnections = false)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await Http.SendAsync(Request(account.StatusUrl, p), cts.Token);
            return XtreamAccountStatus.Parse(await resp.Content.ReadAsStringAsync(cts.Token))?.Problem(countConnections: countConnections);
        }
        catch (Exception) { return null; }
    }

    /// Un flux qui a échoué : pourquoi, si le serveur le dit (compte expiré, accès refusé). null = panne ordinaire,
    /// la réparation automatique continue.
    public static async Task<string?> DiagnoseStream(string streamUrl, string userAgent, string referer)
    {
        if (!streamUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        int code;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var req = new HttpRequestMessage(HttpMethod.Get, streamUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent.Length > 0 ? userAgent : LiveOptions.DefaultUserAgent);
            if (referer.Length > 0) req.Headers.TryAddWithoutValidation("Referer", referer);
            req.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
            // seulement l'en-tête : on ne télécharge pas le flux
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            code = (int)resp.StatusCode;
        }
        catch (Exception) { return null; }
        if (!(code is >= 400 and < 500 || code >= 800)) return null;
        var account = XtreamAccount.FromStreamUrl(streamUrl)
            ?? Shared.Playlists.Select(x => XtreamAccount.FromPlaylistUrl(x.Source)).OfType<XtreamAccount>().FirstOrDefault();
        if (account != null && await AccountProblem(account, null, countConnections: true) is { } why) return why;
        return code is 401 or 403
            ? $"Le serveur IPTV refuse ce flux (HTTP {code}) : identifiants refusés, abonnement expiré, ou trop de connexions."
            : null;
    }

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    static HttpRequestMessage Request(string url, IPTVPlaylist? p)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", p?.UserAgent is { Length: > 0 } ua ? ua : LiveOptions.DefaultUserAgent);
        if (p?.Referer is { Length: > 0 } r) req.Headers.TryAddWithoutValidation("Referer", r);
        return req;
    }

    public static async Task<byte[]> Data(string url, IPTVPlaylist? p)
    {
        // délai d'inactivité : un serveur bloqué ne laisse pas un chargement sans fin
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var resp = await Http.SendAsync(Request(url, p), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!resp.IsSuccessStatusCode) throw new IPTVHttpException((int)resp.StatusCode);
        // le délai vaut pour l'attente de la réponse ; la lecture d'une grosse playlist peut prendre plus longtemps
        return await resp.Content.ReadAsByteArrayAsync();
    }

    static async Task<string> Text(string url, IPTVPlaylist? p) => Encoding.UTF8.GetString(await Data(url, p));

    async Task LoadGuide(string source, IPTVPlaylist? playlist)
    {
        var cacheFile = Path.Combine(cacheDir, "guide.xml");
        var age = File.Exists(cacheFile) ? (DateTime.UtcNow - File.GetLastWriteTimeUtc(cacheFile)).TotalSeconds : double.PositiveInfinity;
        if (!File.Exists(cacheFile) || age > 6 * 3600)
        {
            try
            {
                var d = source.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? await Data(source, playlist)
                    : await File.ReadAllBytesAsync(ExpandHome(source));
                var data = Gunzip(d) ?? d;
                await File.WriteAllBytesAsync(cacheFile + ".tmp", data);
                File.Move(cacheFile + ".tmp", cacheFile, overwrite: true);
            }
            catch (Exception) { }
        }
        if (!File.Exists(cacheFile)) return;
        var g = await Task.Run(() =>
        {
            try { using var s = File.OpenRead(cacheFile); return ProgramGuide.Parse(s); }
            catch (Exception) { return null; }
        });
        await UiThread.Switch();
        if (g != null) { guide = g; Raise(nameof(Guide)); }
    }

    /// Guides souvent fournis en .xml.gz.
    public static byte[]? Gunzip(byte[] d)
    {
        if (d.Length <= 18 || d[0] != 0x1f || d[1] != 0x8b) return null;
        try
        {
            using var input = new GZipStream(new MemoryStream(d), CompressionMode.Decompress);
            using var outp = new MemoryStream();
            input.CopyTo(outp);
            return outp.ToArray();
        }
        catch (InvalidDataException) { return null; }
    }

    // MARK: favoris, récentes, reprise

    public bool IsFavorite(IPTVEntry e) => favorites.Contains(e.Id);

    public void ToggleFavorite(IPTVEntry e)
    {
        if (!favorites.Remove(e.Id)) favorites.Add(e.Id);
        SaveState();
        Raise(nameof(Favorites));
    }

    public void MoveFavorite(int from, int to)
    {
        if (from < 0 || from >= favorites.Count) return;
        var id = favorites[from];
        favorites.RemoveAt(from);
        favorites.Insert(Math.Clamp(to > from ? to - 1 : to, 0, favorites.Count), id);
        SaveState();
        Raise(nameof(Favorites));
    }

    public void Played(IPTVEntry e)
    {
        recents.Remove(e.Id);
        recents.Insert(0, e.Id);
        SaveState();
        Raise(nameof(Recents));
    }

    /// Fichier des noms seulement (type, groupe, nom), pour améliorer la reconnaissance des chaînes : aucune adresse,
    /// aucun identifiant. Dans Téléchargements.
    public string? ExportNames()
    {
        static string Clean(string s) => s.Contains("://") ? "" : s.Replace('\t', ' ').Replace('\n', ' ');
        var lines = new List<string> { "type\tgroupe\tnom" };
        foreach (var c in rawChannels) lines.Add($"direct\t{Clean(c.Group)}\t{Clean(c.Name)}");
        foreach (var v in vodLookup.Refs.Where(v => v.Episode == null || v.Episode == 1))
            lines.Add($"{(v.Kind == IPTVKind.Series ? "serie" : "film")}\t\t{Clean(v.Name)}");
        var path = Path.Combine(AppPaths.Downloads, "Strapontin-noms-des-chaines.tsv");
        try { Directory.CreateDirectory(AppPaths.Downloads); File.WriteAllText(path, string.Join("\n", lines)); return path; }
        catch (Exception) { return null; }
    }

    /// « Tester la connexion » : ce qui se passe quand on contacte le serveur, sans afficher l'adresse ni les identifiants.
    public static async Task<string> TestConnection(IPTVPlaylist p)
    {
        var ua = p.UserAgent.Length == 0 ? LiveOptions.DefaultUserAgent : p.UserAgent;
        var account = XtreamAccount.FromPlaylistUrl(p.Source);
        var target = account?.Api("get_server_info") ?? p.Source;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var url) || !url.Scheme.StartsWith("http", StringComparison.Ordinal))
            return File.Exists(ExpandHome(p.Source)) ? "Fichier local : lisible." : "Ni une adresse ni un fichier existant.";
        var port = url.IsDefaultPort ? (url.Scheme == "https" ? " (443)" : " (80)") : $":{url.Port}";
        var lines = new List<string> { $"Serveur {url.Scheme}{port} · User-Agent « {ua} »" };
        var t0 = DateTime.UtcNow;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var resp = await Http.SendAsync(Request(target, p), cts.Token);
            var d = await resp.Content.ReadAsByteArrayAsync(cts.Token);
            var code = (int)resp.StatusCode;
            lines.Add($"Réponse HTTP {code} en {(DateTime.UtcNow - t0).TotalSeconds:0.0} s, {Format.Size(d.Length)}");
            if (account != null && Json.ParseNode(Encoding.UTF8.GetString(d)) is JsonObject j && j["user_info"] is JsonObject info)
            {
                var auth = info["auth"]?.ToString() == "1";
                lines.Add(auth ? $"Compte reconnu · état : {info["status"]?.ToString() ?? "?"}" : "Identifiants refusés par le serveur");
            }
            lines.Add(code is >= 200 and < 300 ? "✓ Connexion OK" : "✗ " + Explain(new IPTVHttpException(code)));
        }
        catch (Exception e)
        {
            lines.Add("✗ " + Explain(e));
        }
        return string.Join("\n", lines);
    }

    public IPTVEntry? Channel(string id) =>
        channelByID.GetValueOrDefault(id) ?? (groupOf.TryGetValue(id, out var g) ? channelByID.GetValueOrDefault(g) : null);

    /// Favoris et récentes enregistrés avec l'identifiant d'une entrée de playlist : ramenés à leur chaîne.
    void MigrateIDs()
    {
        List<string> Map(List<string> ids)
        {
            var seen = new HashSet<string>();
            return ids.Select(i => channelByID.ContainsKey(i) ? i : groupOf.GetValueOrDefault(i) ?? i).Where(seen.Add).ToList();
        }
        var f = Map(favorites);
        var r = Map(recents);
        if (!f.SequenceEqual(favorites) || !r.SequenceEqual(recents))
        {
            favorites = f; recents = r; SaveState();
            Raise(nameof(Favorites)); Raise(nameof(Recents));
        }
    }

    public List<IPTVEntry> FavoriteChannels => favorites.Select(Channel).OfType<IPTVEntry>().ToList();
    public List<IPTVEntry> RecentChannels => recents.Select(Channel).OfType<IPTVEntry>().ToList();

    /// Autres adresses de la même chaîne (même tvg-id ou même nom) : sources de secours.
    public List<string> Alternates(IPTVEntry e)
    {
        var chosen = PreferredVariant(e)?.Url ?? e.Url;
        var outp = Variants(e).Select(v => v.Url).Where(u => u != chosen).ToList();
        // même tvg-id sous un autre nom
        if (e.TvgId is { } t)
            foreach (var c in channels.Where(c => c.Id != e.Id && c.TvgId == t)) outp.AddRange(Variants(c).Select(v => v.Url));
        return outp;
    }

    public IPTVPlaylist? Playlist(IPTVEntry e) => playlists.FirstOrDefault(p => p.Id == e.Playlist) ?? playlists.FirstOrDefault();

    public void ClearProgress(string key)
    {
        progress.Remove(key);
        SaveState();
        Raise(nameof(Progress));
    }

    public void SaveProgress(string key, double position, double duration)
    {
        progress[key] = [position, duration, Clock.Now];
        if (streams.FindIndex(s => s.Key == key) is var i and >= 0) streams[i] = streams[i] with { Date = Clock.Now };
        SaveState();
        Raise(nameof(Progress));
    }

    // MARK: films et séries

    readonly Dictionary<string, VODRef> shownRefs = [];
    /// Titres IPTV montrés dans la recherche : retrouvés par leur identifiant pour leur page.
    public void Remember(VODRef r) => shownRefs[r.Id] = r;
    public VODRef? Remembered(string id) => shownRefs.GetValueOrDefault(id) ?? vodLookup.Refs.FirstOrDefault(r => r.Id == id);

    /// Adresse de lecture d'un film (ou d'un épisode de playlist sans API).
    public string? Url(VODRef r)
    {
        if (r.Url is { } u) return u;
        if (r.Kind != IPTVKind.Movie || r.Stream is not { } id || XtreamAccount is not { } account) return null;
        return account.MovieUrl(id, r.Ext ?? "mp4");
    }

    XtreamAccount? XtreamAccount => playlists.Select(p => Core.XtreamAccount.FromPlaylistUrl(p.Source)).OfType<XtreamAccount>().FirstOrDefault();
    IPTVPlaylist? XtreamPlaylist => playlists.FirstOrDefault(p => Core.XtreamAccount.FromPlaylistUrl(p.Source) != null);

    readonly Dictionary<string, Task> loadingEpisodes = [];

    /// Épisodes d'une série : get_series_info à l'ouverture (Xtream), sinon les lignes de la playlist.
    /// Versions dont la liste d'épisodes n'a pas pu être lue (date de l'échec), pour la redemander.
    readonly Dictionary<string, DateTime> episodesFailed = [];

    /// Une demande ratée (serveur lent, coupure) ne bloque pas la série jusqu'au relancement : on redemande
    /// après un court délai, et deux demandes simultanées pour la même version n'en font qu'une.
    public Task LoadEpisodes(VODRef r)
    {
        if (episodes.ContainsKey(r.Id) && !(episodesFailed.TryGetValue(r.Id, out var failed) && DateTime.UtcNow - failed > TimeSpan.FromSeconds(15)))
            return Task.CompletedTask;
        if (loadingEpisodes.TryGetValue(r.Id, out var t)) return t;
        t = LoadEpisodesNow(r);
        loadingEpisodes[r.Id] = t;
        return t;
    }

    async Task LoadEpisodesNow(VODRef r)
    {
        try
        {
            if (r.Stream is { } sid && r.Kind == IPTVKind.Series && XtreamPlaylist is { } p && XtreamAccount is { } account)
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    if (attempt > 0) await Task.Delay(1500);
                    try
                    {
                        var d = await Text(account.Api("get_series_info", new() { ["series_id"] = sid.ToString() }), p);
                        var list = XtreamParser.Episodes(d, account);
                        await UiThread.Switch();
                        if (list.Count > 0)
                        {
                            episodes[r.Id] = list;
                            episodesFailed.Remove(r.Id);
                            return;
                        }
                    }
                    catch (Exception) { await UiThread.Switch(); }
                }
                // échec : liste vide pour l'affichage, mais notée pour être redemandée
                if (!episodes.TryGetValue(r.Id, out var had) || had.Count == 0) episodes[r.Id] = [];
                episodesFailed[r.Id] = DateTime.UtcNow;
                return;
            }
            episodes[r.Id] = vodLookup.Episodes(r).Select(e => e.Url is { } u && e.Season is { } s && e.Episode is { } n
                ? new VODEpisode(e.Id, s, n, $"Épisode {n}", null, null, null, u) : null).OfType<VODEpisode>().ToList();
        }
        finally
        {
            loadingEpisodes.Remove(r.Id);
            Raise(nameof(Episodes));
        }
    }

    // MARK: programme court (Xtream)

    /// Les programmes d'une chaîne entre deux heures (guide XMLTV, sinon programme court du serveur).
    public List<ProgramGuide.Program> Programs(IPTVEntry e, DateTimeOffset from, DateTimeOffset to)
    {
        var list = (e.TvgId is { } t ? guide.Programs.GetValueOrDefault(t.ToLowerInvariant()) : null) ?? shortEPG.GetValueOrDefault(e.Id) ?? [];
        return list.Where(p => p.Stop > from && p.Start < to).ToList();
    }

    /// Ce qui passe maintenant et ensuite : guide XMLTV s'il y en a un, sinon le programme court demandé au serveur.
    public (ProgramGuide.Program? Now, ProgramGuide.Program? Next) NowNext(IPTVEntry e)
    {
        var g = guide.NowNext(e.TvgId);
        if (g.Now != null || g.Next != null) return g;
        if (!shortEPG.TryGetValue(e.Id, out var list)) return (null, null);
        var now = DateTimeOffset.UtcNow;
        return (list.FirstOrDefault(p => p.Start <= now && now < p.Stop), list.FirstOrDefault(p => p.Start > now));
    }

    readonly Dictionary<string, DateTime> epgAsked = [];

    /// Le serveur a déjà donné un programme court pour cette chaîne (même vide).
    public bool HasShortEPG(IPTVEntry e) => shortEPG.ContainsKey(e.Id);

    /// Programme court d'une chaîne affichée (en tête d'« En direct », dans le lecteur) : une requête, gardée 15 min.
    public async Task LoadShortEPG(IPTVEntry e)
    {
        if (guide.NowNext(e.TvgId).Now != null || XtreamAccount is not { } account || XtreamPlaylist is not { } p) return;
        if (epgAsked.TryGetValue(e.Id, out var at) && (DateTime.UtcNow - at).TotalSeconds <= 900) return;
        var raw = Variants(e).FirstOrDefault()?.Id ?? e.Id;
        var slash = raw.LastIndexOf('/');
        if (slash < 0 || slash + 1 >= raw.Length || raw[slash + 1] != 'x' || !int.TryParse(raw[(slash + 2)..], out var sid)) return;
        epgAsked[e.Id] = DateTime.UtcNow;
        try
        {
            var d = await Text(account.Api("get_short_epg", new() { ["stream_id"] = sid.ToString(), ["limit"] = "10" }), p);
            await UiThread.Switch();
            shortEPG[e.Id] = XtreamParser.ShortEpg(d);
            Raise(nameof(Guide));
        }
        catch (Exception) { }
    }
}
