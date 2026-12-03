using Strapontin.Core;

namespace Strapontin.Services;

/// L'indexeur Torznab dans Strapontin : recherche, envoi au moteur de téléchargement et suivi automatique des films / séries.
public sealed class TrackerModel : Observable
{
    public static TrackerModel Shared { get; } = new();

    string apiKey, endpoint, movieCategories, tvCategories;
    bool fromBuild, autoEnabled, searching;
    int checkMinutes;
    GrabPreferences prefs = new();
    List<Follow> follows = [];
    List<GrabRecord> history = [];
    List<TorznabItem> results = [];
    string? error;
    DateTime? lastCheck;
    readonly List<string> log = [];
    TorznabClient? client;
    bool incompleteChecked;
    CancellationTokenSource? loop;
    readonly string statePath = AppPaths.File("tracker.json");

    /// Clé API : un fichier à part dans le dossier de l'app.
    public static string KeyPath => AppPaths.File("indexer-key");

    public string ApiKey
    {
        get => apiKey;
        set
        {
            if (!Set(ref apiKey, value)) return;
            var k = value.Trim();
            if (k.Length == 0) { try { File.Delete(KeyPath); } catch (IOException) { } } else SecretFile.Write(k, KeyPath);
            client = null;
            FromBuild = false;
        }
    }
    /// URL complète de l'API Torznab de l'indexeur (Jackett, Prowlarr ou l'indexeur lui-même).
    public string Endpoint { get => endpoint; set { if (Set(ref endpoint, value)) { Defaults.Set("indexerURL", value); client = null; FromBuild = false; } } }
    /// Indexeur venu de la configuration de compilation, tant qu'on n'a pas touché aux réglages.
    public bool FromBuild { get => fromBuild; private set { if (Set(ref fromBuild, value)) Defaults.Set("indexerFromBuild", value); } }
    /// Catégories Newznab, séparées par des virgules (vide = 2000 pour les films, 5000 pour les séries).
    public string MovieCategories { get => movieCategories; set { if (Set(ref movieCategories, value)) { Defaults.Set("indexerMovieCategories", value); client = null; } } }
    public string TvCategories { get => tvCategories; set { if (Set(ref tvCategories, value)) { Defaults.Set("indexerTVCategories", value); client = null; } } }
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
        // STRAPONTIN_INDEXER_KEY : essais dans une copie isolée de l'app, sans recopier la clé
        apiKey = Environment.GetEnvironmentVariable("STRAPONTIN_INDEXER_KEY") is { Length: > 0 } ek ? ek : SecretFile.Read(KeyPath) ?? "";
        endpoint = Defaults.Get<string>("indexerURL") ?? "";
        fromBuild = Defaults.Get<bool?>("indexerFromBuild") ?? false;
        movieCategories = Defaults.Get<string>("indexerMovieCategories") ?? "";
        tvCategories = Defaults.Get<string>("indexerTVCategories") ?? "";
        autoEnabled = Defaults.Get<bool?>("trackerAuto") ?? true;
        checkMinutes = Defaults.Get<int?>("trackerMinutes") ?? 15;
        LoadState();
    }

    public bool Configured => (apiKey.Trim().Length > 0 && endpoint.Trim().Length > 0) || Essai.FakeTracker != null;

    public static List<int> Categories(string s) =>
        s.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var n) ? (int?)n : null).OfType<int>().ToList();

    /// Client pour l'adresse et la clé données (bouton « Tester » des réglages compris).
    public TorznabClient MakeClient(string? endpoint = null, string? apiKey = null)
    {
        var mc = Categories(movieCategories);
        var tc = Categories(tvCategories);
        return new TorznabClient(endpoint ?? this.endpoint, apiKey ?? this.apiKey, mc.Count > 0 ? mc : null, tc.Count > 0 ? tc : null);
    }

    TorznabClient Tracker()
    {
        if (!Configured) throw TorznabException.NoKey();
        // copie d'essai : indexeur factice local (torrents publics), sans la clé
        return client ??= Essai.FakeTracker is { } fake ? new TorznabClient(fake, "essai") : MakeClient();
    }

    // MARK: recherche manuelle

    public void Search(string q, MediaKind? kind) => Run(async () =>
    {
        var t = Tracker();
        var cats = kind == MediaKind.Movie ? t.MovieCategories : kind == MediaKind.Tv ? t.TvCategories : [.. t.MovieCategories, .. t.TvCategories];
        var r = await t.Search(q, cats);
        await UiThread.Switch();
        Results = r;
    });

    /// Tous les résultats pour une fiche (bouton « Chercher » de la fiche).
    public void Search(Media media, int? season = null) => Run(async () =>
    {
        var t = Tracker();
        var r = media.Kind == MediaKind.Movie
            ? await t.SearchMovie(media.OriginalTitle ?? media.Title, media.Year, media.TmdbId, media.ImdbId)
            : await t.SearchTV(media.OriginalTitle ?? media.Title, [media.Title], season, null, media.ImdbId, media.TvdbId);
        await UiThread.Switch();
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
        TorznabClient t;
        try { t = Tracker(); } catch (Exception) { return []; }
        var q = query.Trim().ToLowerInvariant();
        if (!availabilityCache.TryGetValue(q, out var items))
        {
            try { items = await t.Search(q, [.. t.MovieCategories, .. t.TvCategories]); } catch (Exception) { return []; }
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
            ? await t.SearchMovie(media.OriginalTitle ?? media.Title, media.Year, media.TmdbId, media.ImdbId)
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

    public void Start() => RestartLoop();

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
            var items = await t.Search("", [.. t.MovieCategories, .. t.TvCategories], 100);
            await UiThread.Switch();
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
                ? await t.SearchMovie(f.OriginalTitle ?? f.Title, f.Year, f.TmdbId, f.ImdbId)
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
