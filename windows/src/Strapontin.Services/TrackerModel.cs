using Strapontin.Core;

namespace Strapontin.Services;

/// L'indexeur Torznab dans Strapontin : recherche, envoi au moteur de téléchargement et suivi automatique des films / séries.
public sealed class TrackerModel : Observable
{
    public static TrackerModel Shared { get; } = new();

    List<IndexerConfig> indexers;
    readonly Dictionary<string, string> keys = [];
    string? sourceWarnings;
    bool autoEnabled, searching;
    int checkMinutes;
    GrabPreferences prefs = new();
    List<Follow> follows = [];
    List<GrabRecord> history = [];
    List<TorznabItem> results = [];
    string? error;
    DateTime? lastCheck;
    readonly List<string> log = [];
    IndexerPool? pool;
    bool incompleteChecked;
    CancellationTokenSource? loop;
    readonly string statePath = AppPaths.File("tracker.json");

    /// Clé API : un fichier à part dans le dossier de l'app.
    public static string KeyPath => AppPaths.File("indexer-key");

    /// Fichier de clé d'une source ; celle reprise de l'indexeur unique garde « indexer-key ».
    public static string KeyPathFor(string id) => id == IndexerConfig.PrimaryId ? KeyPath : AppPaths.File($"indexer-{id}-key");

    /// Les sources, dans l'ordre de priorité : toutes sont interrogées, la première l'emporte sur un doublon,
    /// les suivantes servent de secours quand elle est en panne ou n'a rien.
    public IReadOnlyList<IndexerConfig> Indexers => indexers;

    void SaveIndexers()
    {
        Defaults.Set("indexers", indexers);
        pool = null;
        Raise(nameof(Indexers));
        Raise(nameof(Configured));
    }

    /// Modifie une source (réglages) puis l'enregistre.
    public void Update(string id, Action<IndexerConfig> change, bool resetsBuild = false)
    {
        if (indexers.FirstOrDefault(x => x.Id == id) is not { } ix) return;
        change(ix);
        if (resetsBuild) ix.FromBuild = false;
        Defaults.Set("indexers", indexers);
        pool = null;
        Raise(nameof(Configured));
    }

    public string Key(string id) => keys.GetValueOrDefault(id, "");

    public void SetKey(string id, string value)
    {
        var k = value.Trim();
        var path = KeyPathFor(id);
        if (k.Length == 0) { try { File.Delete(path); } catch (IOException) { } keys.Remove(id); }
        else { SecretFile.Write(k, path); keys[id] = k; }
        Update(id, _ => { }, resetsBuild: true);
    }

    public void AddIndexer(IndexerKind kind)
    {
        indexers.Add(new IndexerConfig { Kind = kind, Name = (kind == IndexerKind.Site ? "Site " : "Source ") + (indexers.Count + 1) });
        SaveIndexers();
    }

    /// Retire une source et sa clé.
    public void RemoveIndexer(string id)
    {
        indexers.RemoveAll(x => x.Id == id);
        try { File.Delete(KeyPathFor(id)); } catch (IOException) { }
        keys.Remove(id);
        SaveIndexers();
    }

    public void MoveIndexer(string id, int offset)
    {
        var i = indexers.FindIndex(x => x.Id == id);
        var j = i + offset;
        if (i < 0 || j < 0 || j >= indexers.Count) return;
        (indexers[i], indexers[j]) = (indexers[j], indexers[i]);
        SaveIndexers();
    }

    /// Télécharge la définition d'un site (nom Prowlarr ou adresse du fichier) et la garde avec la source.
    public async Task<SiteDefinition> LoadDefinition(string id, string idOrUrl)
    {
        var (yaml, def) = await SiteDefinition.Fetch(idOrUrl);
        await UiThread.Switch();
        // nom par défaut, ou celui de la définition d'avant : il prend le nom du nouveau site
        var old = indexers.FirstOrDefault(x => x.Id == id) is { } cur ? SiteDefinitionOf(cur)?.Name : null;
        Update(id, ix =>
        {
            ix.DefinitionId = idOrUrl.Trim();
            ix.Definition = yaml;
            if (ix.Name.Length == 0 || ix.Name.StartsWith("Site ") || ix.Name == old) ix.Name = def.Name;
        });
        Raise(nameof(Indexers));
        return def;
    }

    // MARK: liste des sites publics (Prowlarr), chargée à l'ouverture du choix et gardée une semaine

    List<SiteCatalog.Entry> catalog = [];
    double? catalogProgress;
    string? catalogError;
    public IReadOnlyList<SiteCatalog.Entry> Catalog => catalog;
    public double? CatalogProgress { get => catalogProgress; private set => Set(ref catalogProgress, value); }
    public string? CatalogError { get => catalogError; private set => Set(ref catalogError, value); }
    static string CatalogFile => AppPaths.File("site-catalog.json");

    public async Task LoadCatalog(bool force = false)
    {
        await UiThread.Switch();
        if (catalog.Count == 0)
        {
            try
            {
                if (System.Text.Json.JsonSerializer.Deserialize<List<SiteCatalog.Entry>>(File.ReadAllText(CatalogFile)) is { } saved)
                { catalog = SiteCatalog.Sort(saved, "fr"); Raise(nameof(Catalog)); }
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
        }
        var age = File.Exists(CatalogFile) ? DateTime.Now - File.GetLastWriteTime(CatalogFile) : TimeSpan.MaxValue;
        if (!(force || catalog.Count == 0 || age > TimeSpan.FromDays(7)) || CatalogProgress != null) return;
        CatalogProgress = 0;
        CatalogError = null;
        try
        {
            var l = await SiteCatalog.Load("fr", progress: x => UiThread.Post(() => { if (CatalogProgress != null) CatalogProgress = x; }));
            await UiThread.Switch();
            catalog = l;
            Raise(nameof(Catalog));
            try { File.WriteAllText(CatalogFile, System.Text.Json.JsonSerializer.Serialize(l)); } catch (IOException) { }
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            if (catalog.Count == 0) CatalogError = "Liste indisponible : " + e.Message;
        }
        CatalogProgress = null;
        ScreenCatalog();
    }

    /// Sites de la liste que le moteur ne sait pas lire (Cloudflare, méthode non gérée…) : marqués dans la liste,
    /// non ajoutables pendant un mois (un site peut retirer sa protection).
    public sealed record Unsupported(string Reason, DateTime Date, double? Days = null)
    {
        /// Durée de la mise à l'écart, en jours (défaut 30 ; moins pour un site qui ne répond pas ou a changé de page).
        public bool Expired => (DateTime.Now - Date).TotalDays > (Days ?? 30);
    }

    Dictionary<string, Unsupported> unsupportedSites =
        (Defaults.Get<Dictionary<string, Unsupported>>("siteUnsupported") ?? []).Where(kv => !kv.Value.Expired).ToDictionary();
    /// Sites de la liste vérifiés par une vraie recherche (date) : seuls ceux-là sont proposés à l'ajout.
    Dictionary<string, DateTime> verifiedSites =
        (Defaults.Get<Dictionary<string, DateTime>>("siteVerified") ?? []).Where(kv => (DateTime.Now - kv.Value).TotalDays < 7).ToDictionary();

    public string? UnsupportedReason(string definitionId) => unsupportedSites.TryGetValue(definitionId, out var u) ? u.Reason : null;
    public bool IsVerified(string definitionId) => verifiedSites.ContainsKey(definitionId);

    void MarkUnsupported(string id, Unsupported u)
    {
        unsupportedSites[id] = u;
        Defaults.Set("siteUnsupported", unsupportedSites);
        Raise(nameof(Catalog));
    }

    void MarkVerified(string id)
    {
        verifiedSites[id] = DateTime.Now;
        Defaults.Set("siteVerified", verifiedSites);
        Raise(nameof(Catalog));
    }

    (int Done, int Total)? screening;
    /// Vérification des sites de la liste en cours : faits / total.
    public (int Done, int Total)? Screening { get => screening; private set => Set(ref screening, value); }
    bool screeningRuns;

    /// Ce qu'un site de la liste a donné à la vérification.
    public abstract record Screen
    {
        public sealed record Works : Screen;
        public sealed record NotUsable(string Reason, double Days) : Screen;
        public sealed record Unknown : Screen;
    }

    /// Vérifie en fond chaque site public de la liste (définition, puis une vraie recherche), une fois par semaine :
    /// la liste ne propose que ceux qui marchent ; les autres sont mis à l'écart avec leur raison.
    public void ScreenCatalog()
    {
        if (screeningRuns) return;
        var todo = catalog.Where(e => e.IsPublic && !verifiedSites.ContainsKey(e.Id) && !unsupportedSites.ContainsKey(e.Id)).ToList();
        if (todo.Count == 0) return;
        screeningRuns = true;
        Screening = (0, todo.Count);
        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(6);
            var tasks = todo.Select(async e =>
            {
                await gate.WaitAsync();
                Screen r;
                try { r = await ScreenSite(e.Id); } finally { gate.Release(); }
                UiThread.Post(() =>
                {
                    switch (r)
                    {
                        case Screen.Works: MarkVerified(e.Id); break;
                        case Screen.NotUsable n: MarkUnsupported(e.Id, new Unsupported(n.Reason, DateTime.Now, n.Days)); break;
                    }
                    if (Screening is { } s) Screening = (s.Done + 1, s.Total);
                });
            });
            await Task.WhenAll(tasks);
            UiThread.Post(() => { Screening = null; screeningRuns = false; });
        });
    }

    /// Un site : sa définition se lit-elle, et une recherche (« Dune », sinon les derniers ajouts) donne-t-elle des résultats ?
    public static async Task<Screen> ScreenSite(string id)
    {
        SiteDefinition def;
        try { def = (await SiteDefinition.Fetch(id)).Definition; }
        catch (SiteDefinition.DefinitionUnreadable e) { return new Screen.NotUsable(e.Message, 30); }
        catch (Exception) { return new Screen.Unknown(); }   // GitHub injoignable : on réessaiera
        if (def.UnsupportedReason is { } why) return new Screen.NotUsable($"Ce site {why}.", 30);
        var s = new SiteIndexer(def, "");
        try
        {
            var search = Task.Run(async () =>
            {
                var n = (await s.Search(TrialTitle)).Count;
                return n > 0 ? n : (await s.Search("")).Count;
            });
            if (await Task.WhenAny(search, Task.Delay(TimeSpan.FromSeconds(40))) != search)
                return new Screen.NotUsable($"{id} ne répond pas : pas de réponse à temps.", 3);
            return await search > 0 ? new Screen.Works() : new Screen.NotUsable("Aucun résultat lisible sur ce site.", 7);
        }
        // définitif (Cloudflare…) : un mois ; ne répond pas ou page changée : on revérifie dans quelques jours
        catch (SiteIndexerException e) { return new Screen.NotUsable(e.Message, e.IsPermanent ? 30 : 3); }
        catch (Exception e) { return new Screen.NotUsable(e.Message, 3); }
    }

    /// Branche un site de la liste : définition chargée, puis une vraie recherche. Un site que Strapontin ne pourra
    /// jamais lire (Cloudflare, méthode non gérée, définition illisible) n'est pas ajouté ; une panne passagère, si.
    /// Renvoie ce qu'il faut dire sur la ligne du site.
    public async Task<string> AddSite(SiteCatalog.Entry e)
    {
        var ix = new IndexerConfig { Kind = IndexerKind.Site, Name = e.Name, Enabled = true };
        indexers.Add(ix);
        SaveIndexers();
        Raise(nameof(Indexers));
        SiteDefinition def;
        try { def = await LoadDefinition(ix.Id, e.Id); }
        catch (Exception ex)
        {
            await UiThread.Switch();
            RemoveIndexer(ix.Id);
            Raise(nameof(Indexers));
            if (ex is SiteDefinition.DefinitionUnreadable) MarkUnsupported(e.Id, new Unsupported(ex.Message, DateTime.Now));
            return "Non ajouté : " + ex.Message;
        }
        await UiThread.Switch();
        if (def.UnsupportedReason is { } why)
        {
            RemoveIndexer(ix.Id);
            Raise(nameof(Indexers));
            MarkUnsupported(e.Id, new Unsupported($"Ce site {why}.", DateTime.Now));
            return $"Non ajouté : ce site {why}.";
        }
        var t = await Trial(indexers.FirstOrDefault(x => x.Id == ix.Id) ?? ix);
        await UiThread.Switch();
        if (t.Ok) { MarkVerified(e.Id); return t.Message; }
        if (t.Permanent)
        {
            RemoveIndexer(ix.Id);
            Raise(nameof(Indexers));
            MarkUnsupported(e.Id, new Unsupported(t.Message, DateTime.Now));
            return "Non ajouté : " + t.Message;
        }
        return "Ajouté, mais l'essai a échoué (panne passagère ?) : " + t.Message;
    }

    public bool HasSite(string definitionId) => indexers.Any(x => x.DefinitionId == definitionId);

    /// Journal des recherches (Logs\recherches.log) : ce que chaque source a répondu, pour comprendre une fiche vide.
    /// Gardé court (les 400 dernières lignes).
    public static void Journal(string line)
    {
        lock (JournalLock)
        {
            try
            {
                var path = Path.Combine(AppPaths.Logs, "recherches.log");
                var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
                lines.Add(DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz") + " " + line);
                File.WriteAllLines(path, lines.TakeLast(400));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static readonly object JournalLock = new();

    /// Sources en panne lors de la dernière recherche, à afficher sans masquer les résultats des autres.
    public string? SourceWarnings { get => sourceWarnings; private set => Set(ref sourceWarnings, value); }

    public bool AutoEnabled { get => autoEnabled; set { if (Set(ref autoEnabled, value)) { Defaults.Set("trackerAuto", value); RestartLoop(); } } }
    public int CheckMinutes { get => checkMinutes; set { if (Set(ref checkMinutes, value)) { Defaults.Set("trackerMinutes", value); RestartLoop(); } } }
    public GrabPreferences Prefs { get => prefs; set { prefs = value; Raise(); SaveState(); } }
    public IReadOnlyList<Follow> Follows => follows;
    public IReadOnlyList<GrabRecord> History => history;

    public List<TorznabItem> Results { get => results; set => Set(ref results, value); }
    public bool Searching { get => searching; set => Set(ref searching, value); }
    public string? Error { get => error; set => Set(ref error, value); }
    public DateTime? LastCheck { get => lastCheck; set => Set(ref lastCheck, value); }
    public IReadOnlyList<string> Log => log;

    /// Indexeur fourni à la compilation (copie personnelle, jamais en CI : voir Strapontin.App.csproj) ou, pendant le
    /// développement, par les variables d'environnement INDEXER_URL / INDEXER_API_KEY. Il ne remplit que des réglages
    /// vides, puis il est recopié dans les réglages : une mise à jour compilée sans indexeur le garde.
    static void AdoptBuiltInIndexer()
    {
        static string? Value(string? built, string env) =>
            (built ?? Environment.GetEnvironmentVariable(env))?.Trim() is { Length: > 0 } v ? v : null;
        var (bUrl, bPath, bKey) = Secrets.Indexer;
        if ((Defaults.Get<string>("indexerURL") ?? "").Length == 0 && Value(bUrl, "INDEXER_URL") is { } url)
        {
            Defaults.Set("indexerURL", Join(url, Value(bPath, "INDEXER_API_PATH") ?? ""));
            Defaults.Set("indexerFromBuild", true);
        }
        if (SecretFile.Read(KeyPath) == null && Value(bKey, "INDEXER_API_KEY") is { } key)
        {
            SecretFile.Write(key, KeyPath);
            Defaults.Set("indexerFromBuild", true);
        }
    }

    /// Adresse de base + chemin de l'API (« https://x » + « /api » ; un chemin vide garde l'adresse telle quelle).
    public static string Join(string @base, string path)
    {
        var b = @base.TrimEnd('/');
        var p = path.Trim();
        return p.Length == 0 ? b : b + (p.StartsWith('/') ? p : "/" + p);
    }

    TrackerModel()
    {
        AdoptBuiltInIndexer();
        // versions à un seul indexeur : ses réglages deviennent la première source (les anciennes clés restent)
        indexers = Defaults.Get<List<IndexerConfig>>("indexers")
            ?? IndexerConfig.Migrate(Defaults.Get<string>("indexerURL"), Defaults.Get<string>("indexerMovieCategories"),
                                     Defaults.Get<string>("indexerTVCategories"), Defaults.Get<bool?>("indexerFromBuild") ?? false,
                                     SecretFile.Read(KeyPath) != null);
        foreach (var ix in indexers) if (SecretFile.Read(KeyPathFor(ix.Id)) is { } k) keys[ix.Id] = k;
        // STRAPONTIN_INDEXER_KEY : essais dans une copie isolée de l'app, sans recopier la clé
        if (Environment.GetEnvironmentVariable("STRAPONTIN_INDEXER_KEY") is { Length: > 0 } ek && indexers.Count > 0) keys[indexers[0].Id] = ek;
        autoEnabled = Defaults.Get<bool?>("trackerAuto") ?? true;
        checkMinutes = Defaults.Get<int?>("trackerMinutes") ?? 15;
        LoadState();
    }

    /// Une source prête : active, avec une adresse et une clé (un site : avec sa définition).
    public bool IsReady(IndexerConfig ix) => ix.Enabled && (ix.Kind == IndexerKind.Site
        ? SiteDefinitionOf(ix) != null
        : ix.Endpoint.Trim().Length > 0 && Key(ix.Id).Trim().Length > 0);

    public bool Configured => indexers.Any(IsReady) || Essai.FakeTracker != null;

    public static SiteDefinition? SiteDefinitionOf(IndexerConfig ix)
    {
        if (ix.Definition is not { } y) return null;
        try { return new SiteDefinition(y); } catch (Exception) { return null; }
    }

    public static List<int> Categories(string s) => IndexerConfig.Categories(s);

    /// Client pour une source Torznab (bouton « Tester » des réglages compris).
    public TorznabClient MakeClient(IndexerConfig ix)
    {
        var mc = Categories(ix.MovieCategories);
        var tc = Categories(ix.TvCategories);
        return new TorznabClient(ix.Endpoint, Key(ix.Id), mc.Count > 0 ? mc : null, tc.Count > 0 ? tc : null);
    }

    public IIndexerSource? MakeSource(IndexerConfig ix) => ix.Kind switch
    {
        IndexerKind.Site => SiteDefinitionOf(ix) is { } d
            ? new SiteIndexer(d, ix.Endpoint, Categories(ix.MovieCategories), Categories(ix.TvCategories)) : null,
        _ => MakeClient(ix),
    };

    /// Dernier essai de chaque source (bouton « Tester », ajout depuis la liste), affiché sur sa ligne.
    readonly Dictionary<string, string> lastTests = [];
    public string? LastTest(string id) => lastTests.GetValueOrDefault(id);

    public sealed record TrialResult(string Message, bool Ok, bool Permanent);

    public const string TrialTitle = "Dune";
    public const string NoDefinition = "Aucune définition chargée : cette source est ignorée. Indique le nom de la définition Prowlarr et clique « Charger », ou retire la source.";

    /// « Tester » : une vraie recherche d'un titre connu (site) ou les capacités de l'API (Torznab).
    public async Task<string> Test(IndexerConfig ix) => (await Trial(ix)).Message;

    public async Task<TrialResult> Trial(IndexerConfig ix)
    {
        TrialResult t;
        try { t = await RunTrial(ix); }
        catch (SiteIndexerException e) { t = new(e.Message, false, e.IsPermanent); }
        catch (Exception e) { t = new(e.Message, false, false); }
        await UiThread.Switch();
        lastTests[ix.Id] = t.Message;
        Raise(nameof(Indexers));
        return t;
    }

    async Task<TrialResult> RunTrial(IndexerConfig ix)
    {
        if (ix.Kind == IndexerKind.Torznab)
        {
            var caps = await MakeClient(ix).Caps();
            return new($"✓ Connecté ({caps.Categories.Count} catégories)", true, false);
        }
        if (SiteDefinitionOf(ix) is not { } def) return new(NoDefinition, false, false);
        if (def.UnsupportedReason is { } why) return new($"Ce site {why} : Strapontin ne peut pas l'utiliser.", false, true);
        var s = new SiteIndexer(def, ix.Endpoint);
        var items = await s.Search(TrialTitle);
        var via = "";
        var configured = (ix.Endpoint.Trim().Length == 0 ? def.Links.FirstOrDefault() : ix.Endpoint) is { } c
            && Uri.TryCreate(c.Contains("://") ? c : "https://" + c, UriKind.Absolute, out var cu) ? cu.Host : null;
        if (configured != null && s.ActiveAddress != configured) via = $" — via {s.ActiveAddress} : {configured} ne répond plus";
        if (items.Count > 0) return new($"✓ Recherche « {TrialTitle} » : {items.Count} résultats{via}", true, false);
        // rien pour ce titre (site d'animés…) : la page des derniers ajouts dit si le site se lit
        var latest = await s.Search("");
        return new($"✓ Site lu ({latest.Count} derniers ajouts), rien pour « {TrialTitle} »{via}", true, false);
    }

    IndexerPool Tracker()
    {
        if (!Configured) throw TorznabException.NoKey();
        // copie d'essai : indexeur factice local (torrents publics), sans la clé
        if (pool != null) return pool;
        pool = Essai.FakeTracker is { } fake
            ? new IndexerPool([new IndexerPool.Entry("essai", "Essai", new TorznabClient(fake, "essai"))])
            : new IndexerPool([.. indexers.Where(IsReady).Select(ix => MakeSource(ix) is { } src ? new IndexerPool.Entry(ix.Id, ix.Name, src) : null)
                                          .OfType<IndexerPool.Entry>()]);
        Journal("Sources interrogées : " + string.Join(", ", indexers.Select(x => $"{x.Name} ({(IsReady(x) ? "prête" : x.Enabled ? "pas prête" : "inactive")})")));
        return pool;
    }

    async Task NoteFailures(IndexerPool p)
    {
        await UiThread.Switch();
        // les sources actives qu'on n'a pas pu interroger le disent aussi, au lieu d'être ignorées en silence
        var idle = indexers.Where(x => x.Enabled && x.Kind == IndexerKind.Site && SiteDefinitionOf(x) == null)
            .Select(x => (x.Name, Message: "aucune définition chargée, source ignorée (Réglages › Recherche)"));
        var all = p.Failures.Select(f => (f.Name, f.Message)).Concat(idle).ToList();
        SourceWarnings = all.Count == 0 ? null : string.Join("\n", all.Select(f => $"{f.Name} : {f.Message}"));
    }

    // MARK: recherche manuelle

    public void Search(string q, MediaKind? kind) => Run(async () =>
    {
        var t = Tracker();
        var r = await t.Search(q, kind);
        await NoteFailures(t);
        Results = r;
    });

    /// Tous les résultats pour une fiche (bouton « Chercher » de la fiche).
    public void Search(Media media, int? season = null) => Run(async () =>
    {
        var t = Tracker();
        var r = media.Kind == MediaKind.Movie
            ? await t.SearchMovie(media.OriginalTitle ?? media.Title, media.Year, media.TmdbId, media.ImdbId, [media.Title])
            : await t.SearchTV(media.OriginalTitle ?? media.Title, [media.Title], season, null, media.ImdbId, media.TvdbId);
        await NoteFailures(t);
        Results = r;
    });

    readonly Dictionary<string, List<TorznabItem>> availabilityCache = [];
    readonly Dictionary<string, int> availabilityById = [];
    /// Nombre de versions par fiche (film), observé par les pastilles : la fiche et la recherche disent la même chose.
    public IReadOnlyDictionary<string, int> AvailabilityById => availabilityById;

    /// Pastilles de la recherche : une seule recherche texte sur l'indexeur pour toute la requête, comptée fiche par fiche
    /// (identifiant TMDb, sinon titre et année). Les premiers films sans résultat sont revérifiés par leur identifiant
    /// TMDb (titre français tapé, release au titre anglais). Mis en cache pour la session.
    public async Task<Dictionary<string, int>> Availability(string query, IReadOnlyList<TMDbSearchResult> found, CancellationToken ct = default)
    {
        if (!Configured || found.Count == 0) return [];
        IndexerPool t;
        try { t = Tracker(); } catch (Exception) { return []; }
        var q = query.Trim().ToLowerInvariant();
        if (!availabilityCache.TryGetValue(q, out var items))
        {
            try { items = await t.Search(q, null); } catch (Exception) { return []; }
            await UiThread.Switch();
            availabilityCache[q] = items;
        }
        var outp = new Dictionary<string, int>();
        foreach (var r in found) outp[Media.MakeKey(r.Kind, r.Id)] = TrackerAvailability.Count(items, r.Kind, r.Id, r.Title, null, r.Year);
        // une fiche déjà ouverte fait foi : même nombre sur l'affiche de la recherche et dans la fiche
        foreach (var (k, n) in availabilityById) if (outp.ContainsKey(k)) outp[k] = n;
        foreach (var r in found.Take(4).Where(r => r.Kind == MediaKind.Movie && outp[Media.MakeKey(r.Kind, r.Id)] == 0))
        {
            if (ct.IsCancellationRequested) break;
            var k = Media.MakeKey(r.Kind, r.Id);
            if (availabilityById.TryGetValue(k, out var known)) { outp[k] = known; continue; }
            List<TorznabItem> f;
            try { f = await t.SearchMovie(r.Title, r.Year, r.Id, null); } catch (Exception) { continue; }
            await UiThread.Switch();
            var n = TrackerAvailability.Count(f, MediaKind.Movie, r.Id, r.Title, null, r.Year);
            availabilityById[k] = n;
            outp[k] = n;
        }
        return outp;
    }

    /// Nombre de versions trouvées par la fiche d'un film (source de vérité pour la pastille de la recherche).
    public void NoteVersions(int count, string key) { availabilityById[key] = count; Raise(nameof(AvailabilityById)); }

    void Run(Func<Task> op)
    {
        Searching = true;
        Error = null;
        _ = Go();
        async Task Go()
        {
            try { await op(); }
            catch (Exception e) { await UiThread.Switch(); Error = e.Message; }
            await UiThread.Switch();
            Searching = false;
        }
    }

    /// Versions dispo pour une fiche, la recommandée en premier (score nul = ne passe pas les préférences).
    /// Avec `episode` : recherche saison + épisode, sans les saisons complètes.
    public async Task<List<RankedRelease>> Versions(Media media, int? season = null, int? episode = null)
    {
        var t = Tracker();
        var items = media.Kind == MediaKind.Movie
            ? await t.SearchMovie(media.OriginalTitle ?? media.Title, media.Year, media.TmdbId, media.ImdbId, [media.Title])
            : await t.SearchTV(media.OriginalTitle ?? media.Title, [media.Title], season, episode, media.ImdbId, media.TvdbId);
        await UiThread.Switch();
        var f = new Follow(media);
        // une série suivie peut avoir sa propre qualité ; une série commencée garde celle de ses épisodes
        var own = Quality(media.Key);
        // langue, qualité et tailles : Mes préférences, puis ce qui a été choisi pour ce titre
        var seriesPrefs = MyPrefs.Shared.Grab(media.Key).Overriding(own);
        var style = media.Kind == MediaKind.Tv && own == null ? Styles([media.Key]).GetValueOrDefault(media.Key) : null;
        var ranked = RankedRelease.Sorted(items.Select(it =>
        {
            var info = ReleaseInfo.Parse(it.ReleaseName);
            // la recherche par titre ramène parfois d'autres œuvres : on ne garde que celle-ci
            if (!AutoGrab.Matches(it, f)) return null;
            if (media.Kind == MediaKind.Tv && season is { } s && info.Season != s) return null;
            if (media.Kind == MediaKind.Tv && season is { } s2 && episode is { } e && !info.IsRelease(s2, e)) return null;
            return new RankedRelease(it, info, ReleasePicker.Score(it, info, seriesPrefs, style));
        }).OfType<RankedRelease>());
        var what = media.Kind == MediaKind.Movie ? media.Title : $"{media.Title} S{season ?? 0}" + (episode is { } ep ? $"E{ep}" : "");
        Journal($"{what} : {items.Count} résultats, {ranked.Count} retenus · [{string.Join(", ", t.Names)}] " + string.Join(" · ", t.Report)
                + " · ex. : " + string.Join(" | ", items.Take(3).Select(x => x.ReleaseName)));
        if (media.Kind == MediaKind.Movie) NoteVersions(ranked.Count, media.Key);
        return ranked;
    }

    readonly HashSet<string> sent = [];

    public sealed record SendingInfo(string MediaKey, ReleaseInfo Info);
    readonly Dictionary<string, SendingInfo> sending = [];
    /// Envois en cours, par release : une série peut en avoir plusieurs à la fois (un par épisode).
    public IReadOnlyDictionary<string, SendingInfo> Sending => sending;
    /// Fiches (clé TMDb) dont un envoi est en cours : la fiche affiche « Envoi… » tout de suite.
    public HashSet<string> Pending => sending.Values.Select(s => s.MediaKey).ToHashSet();

    public bool IsSending(string mediaKey, int season, int episode) => sending.Values.Any(s =>
        s.MediaKey == mediaKey && s.Info.Season == season && (s.Info.Episodes?.Contains(episode) ?? true));

    public bool IsSendingSeason(string mediaKey, int season) => sending.Values.Any(s => s.MediaKey == mediaKey && s.Info.Season == season);

    /// Déjà chez le moteur ? D'après l'empreinte quand on l'a : un téléchargement annulé peut être repris.
    /// Versions envoyées pendant cette session (coche verte à la place du bouton dans les tableaux).
    public IReadOnlySet<string> Sent => sent;

    public bool IsSent(RankedRelease r)
    {
        if (sending.ContainsKey(r.Id)) return true;
        if (r.Item.InfoHash?.ToLowerInvariant() is not { } h) return sent.Contains(r.Id);
        return DownloadsModel.Shared.Torrents.Any(t => t.Hash.Equals(h, StringComparison.OrdinalIgnoreCase));
    }

    readonly Dictionary<string, string> grabErrors = [];
    /// Dernière erreur d'envoi, par fiche, affichée sur la fiche elle-même.
    public IReadOnlyDictionary<string, string> GrabErrors => grabErrors;
    public void ClearGrabError(string key) { if (grabErrors.Remove(key)) Raise(nameof(GrabErrors)); }

    /// Torrents envoyés pour une fiche (et une saison), du plus récent au plus ancien.
    public List<string> Hashes(string mediaKey, int? season = null) =>
        history.AsEnumerable().Reverse().Where(r => r.FollowId == mediaKey && (season == null || r.Season == null || r.Season == season))
            .Select(r => r.InfoHash?.ToLowerInvariant()).OfType<string>().ToList();

    // MARK: envoi au moteur de téléchargement

    /// Dossier où ranger : « Séries » pour les séries, le premier dossier de la bibliothèque pour le reste.
    public static string? Destination(MediaKind? kind)
    {
        var folders = AppSettings.Shared.Folders;
        static bool IsSeries(string f) => f.Contains("série", StringComparison.CurrentCultureIgnoreCase) || f.Contains("serie", StringComparison.CurrentCultureIgnoreCase);
        if (kind == MediaKind.Tv && folders.FirstOrDefault(IsSeries) is { } s) return s;
        return folders.FirstOrDefault(f => !f.Contains("série", StringComparison.CurrentCultureIgnoreCase)) ?? folders.FirstOrDefault();
    }

    public async Task Grab(TorznabItem item, string? dest, Follow? follow = null, Media? media = null)
    {
        var engine = await TorrentEngine.Shared.Client();
        var info = ReleaseInfo.Parse(item.ReleaseName);
        if (item.InfoHash?.ToLowerInvariant() is { } h && (await engine.KnownHashes()).Contains(h))
        {
            await UiThread.Switch();
            // déjà chez le moteur (glissé-déposé…) : rien à renvoyer, mais il prend cette fiche et cet épisode
            if ((media ?? follow?.AsMedia()) is { } m)
                DownloadsModel.Shared.Link(h, m, m.Key, info.Season, info.Episode, info.EpisodeEnd, DownloadSource.Tracker);
            return;
        }
        // une fois pour toutes : qBittorrent marque les fichiers incomplets, la bibliothèque les ignore jusqu'à la fin
        // (le moteur intégré les range déjà dans un dossier à part)
        if (!incompleteChecked && engine is QbitClient qbit)
        {
            try { if (!await qbit.IncompleteFilesHidden()) await qbit.HideIncompleteFiles(); } catch (Exception) { }
            incompleteChecked = true;
        }
        var payload = await Tracker().FetchTorrent(item);
        await UiThread.Switch();
        await Send(payload, item.ReleaseName, media ?? follow?.AsMedia(), info.Season, info.Episode, info.EpisodeEnd, item.InfoHash, dest, engine);
        sent.Add(item.Id);
        Raise(nameof(Sent));
    }

    /// Envoi au moteur + historique. L'empreinte vient de l'indexeur, sinon du .torrent lui-même :
    /// c'est elle qui relie le téléchargement à sa fiche (progression affichée sur la fiche).
    public async Task Send(TorrentPayload payload, string release, Media? media, int? season, int? episode, int? episodeEnd,
                           string? infoHash, string? dest, ITorrentClient engine)
    {
        var hash = (infoHash ?? payload.InfoHash())?.ToLowerInvariant();
        // lien torrent ↔ fiche noté avant l'envoi : l'affiche porte la bonne fiche dès le premier passage
        if (hash != null)
        {
            DownloadsModel.Shared.Link(hash, media, media?.Key, season, episode, episodeEnd, media == null ? DownloadSource.Manual : DownloadSource.Tracker);
            // l'affiche apparaît tout de suite dans « En téléchargement », sans attendre le moteur
            DownloadsModel.Shared.ShowStarting(hash, release, dest);
        }
        try { await engine.Add(payload, dest); }
        catch (Exception)
        {
            await UiThread.Switch();
            if (hash != null) DownloadsModel.Shared.DropStarting(hash);
            throw;
        }
        await UiThread.Switch();
        history.Add(new GrabRecord { FollowId = media?.Key ?? "", Season = season, Episode = episode, InfoHash = hash, Release = release, Date = Clock.Now });
        Note($"↓ {release}");
        SaveState();
        DownloadsModel.Shared.RefreshSoon();
    }

    Media? searchContext;
    /// Fiche d'où l'on a ouvert la recherche « autrement » sur l'indexeur : ce qu'on y prend lui est rattaché.
    public Media? SearchContext { get => searchContext; set => Set(ref searchContext, value); }

    public void GrabManually(TorznabItem item, string? dest)
    {
        var media = searchContext;
        _ = Go();
        async Task Go()
        {
            try { Error = null; await Grab(item, dest ?? Destination(media?.Kind), media: media); }
            catch (Exception e) { await UiThread.Switch(); Error = e.Message; }
        }
    }

    /// Depuis une fiche : l'état (envoi en cours, erreur) s'affiche sur la fiche.
    public void Grab(RankedRelease r, Media media) => Grab([r], media);

    /// Une ou plusieurs releases (« les épisodes manquants ») : toutes marquées « Envoi… » tout de suite, envoyées l'une après l'autre.
    public void Grab(IEnumerable<RankedRelease> releases, Media media)
    {
        var key = media.Key;
        var todo = new List<RankedRelease>();
        foreach (var r in releases.Where(r => !sending.ContainsKey(r.Id)))
        {
            // film : un envoi à la fois ; série : pas deux fois le même épisode
            if (media.Kind == MediaKind.Movie && Pending.Contains(key)) continue;
            if (media.Kind == MediaKind.Tv && r.Info.Season is { } s)
            {
                var busy = r.Info.Episodes is { } eps ? eps.Values.Any(e => IsSending(key, s, e)) : IsSendingSeason(key, s);
                if (busy) continue;
            }
            sending[r.Id] = new SendingInfo(key, r.Info);
            todo.Add(r);
        }
        if (todo.Count == 0) return;
        grabErrors.Remove(key);
        Raise(nameof(Sending));
        _ = Go();
        async Task Go()
        {
            foreach (var r in todo)
            {
                try
                {
                    await Grab(r.Item, Destination(media.Kind), media: media);
                    // avant d'enlever « Envoi… », sinon « Télécharger » réapparaît un instant
                    await DownloadsModel.Shared.Refresh();
                }
                catch (Exception e) { await UiThread.Switch(); grabErrors[key] = e.Message; Raise(nameof(GrabErrors)); }
                await UiThread.Switch();
                sending.Remove(r.Id);
                Raise(nameof(Sending));
            }
        }
    }

    // MARK: suivi

    public bool IsFollowed(Media m) => follows.Any(f => f.Id == m.Key);
    public bool IsFollowed(string key) => follows.Any(f => f.Id == key);

    /// La qualité choisie pour ce titre (Mes préférences sinon). Une seule source : le choix du titre.
    public QualityChoice? Quality(string key) => MyPrefs.Shared.Choice(key)?.Quality ?? follows.FirstOrDefault(f => f.Id == key)?.Quality;
    public void SetQuality(QualityChoice? q, string key) => MyPrefs.Shared.Update(key, c => c with { Quality = q });

    /// Recopie la qualité du titre dans son suivi (téléchargement automatique).
    public void SyncQuality(QualityChoice? q, string key)
    {
        if (follows.FirstOrDefault(f => f.Id == key) is not { } f || f.Quality == q) return;
        f.Quality = q;
        SaveState();
    }

    /// Qualité et source des épisodes déjà dans la bibliothèque, par fiche.
    public Dictionary<string, SeriesStyle> Styles(IEnumerable<string> keys)
    {
        var files = LibraryStore.Shared.Files;
        var outp = new Dictionary<string, SeriesStyle>();
        foreach (var k in keys.Distinct())
        {
            var names = files.Where(f => f.MediaKey == k && f.IsEpisode).Select(f => f.FileName).ToList();
            if (SeriesStyle.From(names) is { } st) outp[k] = st;
        }
        return outp;
    }

    /// backfill : cherche tout de suite (film, ou toutes les saisons manquantes d'une série).
    /// Sans backfill, une série ne prend que ce qui sort, à partir de la dernière saison qu'on a sur le disque.
    public void Follow(Media m, bool backfill)
    {
        if (IsFollowed(m)) return;
        var lastOwned = LibraryStore.Shared.Files.Where(f => f.MediaKey == m.Key).Select(f => f.Season).Max();
        var f = new Follow(m, backfill ? 1 : lastOwned ?? 1) { Quality = MyPrefs.Shared.Choice(m.Key)?.Quality };
        follows.Add(f);
        SaveState();
        Raise(nameof(Follows));
        if (backfill) _ = Backfill(f);
    }

    public void Unfollow(string id)
    {
        follows.RemoveAll(f => f.Id == id);
        SaveState();
        Raise(nameof(Follows));
    }

    public void Start()
    {
        RestartLoop();
        _ = AdoptDefaultSites();
    }

    /// Sites par défaut de la copie personnelle (Secrets.DefaultSites) : chacun est branché une seule fois, dans
    /// l'ordre donné ; un site retiré ensuite dans les réglages ne revient pas. Sans réseau, il sera réessayé au
    /// lancement suivant.
    async Task AdoptDefaultSites()
    {
        var wanted = Secrets.DefaultSites;
        if (wanted.Count == 0) return;
        await UiThread.Switch();
        var done = Defaults.Get<List<string>>("defaultSitesAdopted") ?? [];
        foreach (var id in wanted)
        {
            if (done.Contains(id)) continue;
            if (HasSite(id)) { done.Add(id); Defaults.Set("defaultSitesAdopted", done); continue; }
            // sans nom : il prend celui de la définition une fois chargée
            var ix = new IndexerConfig { Kind = IndexerKind.Site, Name = "", Enabled = true };
            indexers.Add(ix);
            SaveIndexers();
            try
            {
                await LoadDefinition(ix.Id, id);
                await UiThread.Switch();
                done.Add(id);
                Defaults.Set("defaultSitesAdopted", done);
                Journal($"site par défaut branché : {id}");
            }
            catch (Exception e)
            {
                await UiThread.Switch();
                RemoveIndexer(ix.Id);
                Journal($"site par défaut {id} : {e.Message}");
            }
        }
        Raise(nameof(Indexers));
    }

    void RestartLoop()
    {
        loop?.Cancel();
        loop = null;
        if (!autoEnabled) return;
        var cts = new CancellationTokenSource();
        loop = cts;
        _ = Loop(cts.Token);
    }

    async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await CheckNew();
            var m = Math.Max(5, checkMinutes);   // les indexeurs demandent de rester raisonnable
            try { await Task.Delay(TimeSpan.FromMinutes(m), ct); } catch (TaskCanceledException) { return; }
            await UiThread.Switch();
        }
    }

    /// Passage périodique : les 100 derniers films + séries publiés, comparés à la liste de suivi.
    public async Task CheckNew()
    {
        if (!Configured || !TorrentEngine.Shared.Available || follows.Count == 0) return;
        try
        {
            var t = Tracker();
            var items = await t.Search("", null, 100);
            await UiThread.Switch();
            foreach (var f in t.Failures) Note($"✗ {f.Name} : {f.Message}");
            LastCheck = DateTime.Now;
            await Apply(items, follows.ToList());
        }
        catch (Exception e) { await UiThread.Switch(); Error = e.Message; }
    }

    async Task Backfill(Follow f)
    {
        try
        {
            var t = Tracker();
            var items = f.Kind == MediaKind.Movie
                ? await t.SearchMovie(f.OriginalTitle ?? f.Title, f.Year, f.TmdbId, f.ImdbId, [f.Title])
                : await t.SearchTV(f.OriginalTitle ?? f.Title, [f.Title], null, null, f.ImdbId, f.TvdbId);
            await UiThread.Switch();
            await Apply(items, [f]);
        }
        catch (Exception e) { await UiThread.Switch(); Error = e.Message; }
    }

    async Task Apply(List<TorznabItem> items, List<Follow> list)
    {
        var store = LibraryStore.Shared;
        var owned = new Dictionary<string, HashSet<EpisodeKey>>();
        var ownedMovies = new HashSet<string>();
        HashSet<EpisodeKey> Owned(string k) => owned.TryGetValue(k, out var s) ? s : owned[k] = [];
        foreach (var file in store.Files)
        {
            if (file.MediaKey is not { } k) continue;
            if (file.Season is { } s && file.Episode is { } e) Owned(k).Add(new EpisodeKey(s, e));
            else if (!file.IsEpisode) ownedMovies.Add(k);
        }
        // ce qui est déjà chez le moteur compte aussi (choisi à la main, glissé-déposé) : pas de doublon
        await DownloadsModel.Shared.Refresh();
        foreach (var f in list.Where(f => f.Kind == MediaKind.Tv))
        {
            Owned(f.Id).UnionWith(EpisodeRules.Owned(store.Files.Where(x => x.MediaKey == f.Id)));
            Owned(f.Id).UnionWith(EpisodeTransfer.Occupied(DownloadsModel.Shared.AllTransfers(f.Id)));
            foreach (var s in sending.Values.Where(s => s.MediaKey == f.Id))
            {
                if (s.Info.Season is not { } n) continue;
                foreach (var e in s.Info.Episodes?.Values ?? [0]) Owned(f.Id).Add(new EpisodeKey(n, e));
            }
        }
        var languages = new Dictionary<string, List<ReleaseLanguage>>();
        var withChoices = list.Select(f =>
        {
            if (MyPrefs.Shared.Choice(f.Id) is not { } c) return f;
            var copy = f.Clone();
            if (c.Quality is { } q) copy.Quality = q;
            if (c.Language is { } l) languages[f.Id] = l.ReleaseOrder();
            return copy;
        }).ToList();
        var decisions = AutoGrab.Decide(items, withChoices, owned, ownedMovies, history, prefs, Styles(list.Select(f => f.Id)), languages);
        foreach (var dec in decisions)
        {
            // pris à la main pendant ce passage
            if (dec.Follow.Kind == MediaKind.Tv && dec.Info.Season is { } s && dec.Info.Episode is { } e
                && (IsSending(dec.Follow.Id, s, e) || DownloadsModel.Shared.AllTransfers(dec.Follow.Id).Any(t => t.Covers(s, e)))) continue;
            try { await Grab(dec.Item, Destination(dec.Follow.Kind), dec.Follow); }
            catch (Exception ex) { await UiThread.Switch(); Note($"✗ {dec.Item.ReleaseName} : {ex.Message}"); }
        }
    }

    void Note(string s)
    {
        log.Insert(0, $"{DateTime.Now:HH:mm}  {s}");
        if (log.Count > 200) log.RemoveRange(200, log.Count - 200);
        Raise(nameof(Log));
    }

    // MARK: persistance (la clé API est dans son propre fichier, indexer-key, pas ici)

    sealed class State
    {
        public List<Follow> Follows { get; set; } = [];
        public List<GrabRecord> History { get; set; } = [];
        public GrabPreferences Prefs { get; set; } = new();
    }

    void LoadState()
    {
        if (Json.Load<State>(statePath) is not { } s) return;
        follows = s.Follows;
        history = s.History;
        prefs = s.Prefs;
    }

    void SaveState()
    {
        var s = new State { Follows = follows, History = history.TakeLast(2000).ToList(), Prefs = prefs };
        try { Json.Save(statePath, s); } catch (IOException) { }
    }
}
