using Strapontin.Core;

namespace Strapontin.Services;

/// Une version trouvée sur l'indexeur, notée selon les préférences (nil = ne les passe pas).
public sealed record RankedRelease(TorznabItem Item, ReleaseInfo Info, double? Score)
{
    public string Id => Item.Id;

    /// La liste est triée : celles qui passent les préférences d'abord. Vrai pour la première des autres.
    public static bool IsFirstOther(IReadOnlyList<RankedRelease> list, int i) =>
        i < list.Count && list[i].Score == null && (i == 0 || list[i - 1].Score != null);

    /// La recommandée d'abord : la mieux notée, puis la plus partagée.
    public static int Compare(RankedRelease a, RankedRelease b)
    {
        var s = (b.Score ?? -1).CompareTo(a.Score ?? -1);
        return s != 0 ? s : (b.Item.Seeders ?? 0).CompareTo(a.Item.Seeders ?? 0);
    }

    public static List<RankedRelease> Sorted(IEnumerable<RankedRelease> list)
    {
        var l = list.ToList();
        l.Sort(Compare);
        return l;
    }
}

/// Une série, partagée par sa fiche et les fiches de ses épisodes : saisons, épisodes TMDb, versions sur l'indexeur.
/// L'état d'un épisode n'est jamais copié ici : il se calcule à chaque affichage depuis la bibliothèque,
/// le moteur et les envois en cours (une seule source de vérité).
public sealed class SeriesModel : Observable
{
    static readonly Dictionary<int, SeriesModel> Cache = [];

    public static SeriesModel Of(int tmdbId)
    {
        if (Cache.TryGetValue(tmdbId, out var m)) return m;
        return Cache[tmdbId] = new SeriesModel(tmdbId);
    }

    public int TmdbId { get; }
    public string Key { get; }

    Media? media;
    string? loadFailed;
    List<int> tmdbSeasons = [];
    int? selected;
    readonly Dictionary<int, Dictionary<int, EpisodeInfo>> episodes = [];
    readonly HashSet<int> loadingEpisodes = [];
    readonly Dictionary<int, List<RankedRelease>> releases = [];
    readonly HashSet<int> loadingReleases = [];
    readonly Dictionary<int, string> releaseErrors = [];
    readonly HashSet<EpisodeKey> searchingEpisodes = [];

    public Media? Media => media;
    public string? LoadFailed => loadFailed;
    public IReadOnlyList<int> TmdbSeasons => tmdbSeasons;
    /// Saison affichée : gardée au retour d'une fiche d'épisode, et elle suit « Épisode suivant ».
    public int? Selected { get => selected; set => Set(ref selected, value); }
    public IReadOnlyDictionary<int, Dictionary<int, EpisodeInfo>> Episodes => episodes;
    public IReadOnlySet<int> LoadingEpisodes => loadingEpisodes;
    /// Releases de la saison (épisodes et saisons complètes), la recommandée d'abord. Absent = pas encore cherché.
    public IReadOnlyDictionary<int, List<RankedRelease>> Releases => releases;
    public IReadOnlySet<int> LoadingReleases => loadingReleases;
    public IReadOnlyDictionary<int, string> ReleaseErrors => releaseErrors;
    public IReadOnlySet<EpisodeKey> SearchingEpisodes => searchingEpisodes;

    readonly Dictionary<int, DateTime> releasesDate = [];
    Dictionary<EpisodeKey, DateTime> episodeDate = [];
    bool detailed;
    Task? loading;
    const double Freshness = 300;

    static TrackerModel Tracker => TrackerModel.Shared;
    static DownloadsModel Downloads => DownloadsModel.Shared;
    static LibraryStore Store => LibraryStore.Shared;

    SeriesModel(int tmdbId)
    {
        TmdbId = tmdbId;
        Key = Core.Media.MakeKey(MediaKind.Tv, tmdbId);
        media = LibraryStore.Shared.Media.GetValueOrDefault(Key);
    }

    static TMDbClient? TMDb()
    {
        var s = AppSettings.Shared;
        return s.EffectiveTMDbKey.Length == 0 ? null : new TMDbClient(s.EffectiveTMDbKey, s.TMDbLanguage, s.OmdbKey);
    }

    void Changed() => Raise(string.Empty);

    /// Redessine la fiche (un choix d'affichage a changé, pas les données).
    public void Touch() => Changed();

    // MARK: chargement (hors de la tâche de la vue : quitter la page ne doit pas afficher « injoignable »)

    public async Task Load()
    {
        if (detailed) return;
        if (loading != null) { await loading; return; }
        loading = LoadNow();
        try { await loading; } finally { loading = null; }
        if (selected == null) Selected = InitialSeason;
    }

    async Task LoadNow()
    {
        loadFailed = null;
        if (TMDb() is not { } c)
        {
            if (media == null) loadFailed = "Ajoute ta clé TMDb dans Réglages › Fiches.";
            Changed();
            return;
        }
        try
        {
            // toujours la fiche fraîche : une fiche enregistrée avant n'a pas forcément l'identifiant TheTVDB
            var m = await c.Details(MediaKind.Tv, TmdbId);
            var seasons = await c.SeasonNumbers(TmdbId);
            await UiThread.Switch();
            media = m;
            tmdbSeasons = seasons;
            detailed = tmdbSeasons.Count > 0;
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            if (media == null) loadFailed = e.Message;
        }
        Changed();
    }

    public void Show(int season) => _ = Run(async () =>
    {
        await Load();
        await LoadEpisodes(season);
        await LoadReleases(season);
    });

    /// Pour l'épisode suivant : TMDb seulement, pas de recherche sur l'indexeur à chaque lecture.
    public void PrepareNext(int after) => _ = Run(async () =>
    {
        await Load();
        await LoadEpisodes(after);
        if (tmdbSeasons.FirstOrDefault(s => s > after) is var n and > 0 && after > 0) await LoadEpisodes(n);
    });

    /// Les épisodes de cette saison et de la suivante (« À suivre » au lancement).
    public async Task LoadAround(int season)
    {
        await Load();
        await LoadEpisodes(season);
        if (tmdbSeasons.FirstOrDefault(s => s > season) is var n and > 0 && season > 0) await LoadEpisodes(n);
    }

    public void ReloadEpisodes(int season) => _ = LoadEpisodes(season);

    static async Task Run(Func<Task> work)
    {
        try { await work(); } catch (Exception) { }
    }

    async Task LoadEpisodes(int season)
    {
        if ((episodes.TryGetValue(season, out var have) && have.Count > 0) || loadingEpisodes.Contains(season) || TMDb() is not { } c) return;
        loadingEpisodes.Add(season);
        Changed();
        Dictionary<int, EpisodeInfo> got;
        try { got = await c.SeasonEpisodes(TmdbId, season); } catch (Exception) { got = []; }
        await UiThread.Switch();
        episodes[season] = got;
        loadingEpisodes.Remove(season);
        Changed();
    }

    async Task LoadReleases(int season)
    {
        if (!Tracker.Configured || media is not { } m || loadingReleases.Contains(season)) return;
        if (releasesDate.TryGetValue(season, out var d) && (DateTime.UtcNow - d).TotalSeconds < Freshness) return;
        loadingReleases.Add(season);
        Changed();
        try
        {
            var found = SameShow(await Tracker.Versions(m, season), season);
            await UiThread.Switch();
            releases[season] = found;
            releaseErrors.Remove(season);
            releasesDate[season] = DateTime.UtcNow;
            episodeDate = episodeDate.Where(kv => kv.Key.Season != season).ToDictionary();
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            releaseErrors[season] = e.Message;
        }
        loadingReleases.Remove(season);
        Changed();
    }

    /// Fiche d'un épisode : recherche saison + épisode, versée dans la saison (la ligne et la fiche disent le même nombre).
    public void Show(int season, int episode) => _ = Run(async () =>
    {
        await Load();
        await LoadEpisodes(season);
        await LoadReleases(season);
        var k = new EpisodeKey(season, episode);
        if (!Tracker.Configured || media is not { } m || searchingEpisodes.Contains(k)) return;
        if (episodeDate.TryGetValue(k, out var d) && (DateTime.UtcNow - d).TotalSeconds < Freshness) return;
        searchingEpisodes.Add(k);
        Changed();
        try
        {
            var found = SameShow(await Tracker.Versions(m, season, episode), season);
            await UiThread.Switch();
            var all = releases.GetValueOrDefault(season)?.ToList() ?? [];
            var ids = all.Select(r => r.Id).ToHashSet();
            all.AddRange(found.Where(r => ids.Add(r.Id)));
            releases[season] = RankedRelease.Sorted(all);
            releaseErrors.Remove(season);
            episodeDate[k] = DateTime.UtcNow;
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            releaseErrors[season] = e.Message;
        }
        searchingEpisodes.Remove(k);
        Changed();
    });

    /// Retire les homonymes que seule l'année trahit (releases sans identifiant TMDb).
    List<RankedRelease> SameShow(List<RankedRelease> list, int season)
    {
        var dates = (episodes.GetValueOrDefault(season) ?? []).Values.Select(e => e.AirDate).OfType<string>().ToList();
        return list.Where(r => r.Item.TmdbId != null || EpisodeRules.YearFits(r.Info.Year, media?.Year, dates)).ToList();
    }

    // MARK: saisons et épisodes

    public List<MediaFile> Files => Store.Files.Where(f => f.MediaKey == Key).ToList();

    public List<int> Seasons
    {
        get
        {
            var owned = Files.Where(f => f.Episode != null).Select(f => f.Season).OfType<int>();
            var coming = Downloads.AllTransfers(Key).Select(t => t.Season);
            return tmdbSeasons.Concat(owned).Concat(coming).Distinct().Order().ToList();
        }
    }

    /// À l'ouverture : la saison qu'on regarde, sinon celle qui télécharge, sinon la première.
    int InitialSeason
    {
        get
        {
            if (Store.Item(Key) is { } item)
            {
                if ((item.ResumeTarget?.Season ?? item.Files.FirstOrDefault(f => !f.Watched)?.Season) is { } s) return s;
                var have = item.Files.Select(f => f.Season).OfType<int>().ToHashSet();
                var pick = tmdbSeasons.Where(x => !have.Contains(x)).Select(x => (int?)x).FirstOrDefault()
                           ?? (tmdbSeasons.Count > 0 ? tmdbSeasons[^1] : null);
                if (pick is { } s2) return s2;
            }
            if (Downloads.AllTransfers(Key).FirstOrDefault(t => !t.Torrent.IsDone) is { } tr) return tr.Season;
            return Seasons.Where(s => s > 0).Cast<int?>().FirstOrDefault() ?? 1;
        }
    }

    public EpisodeInfo? Info(int season, int episode) => episodes.GetValueOrDefault(season)?.GetValueOrDefault(episode);

    public MediaFile? File(int season, int episode)
    {
        var mine = Files.Where(f => EpisodeRules.Owned([f]).Contains(new EpisodeKey(season, episode))).ToList();
        return mine.FirstOrDefault(f => f.InProgress) ?? mine.FirstOrDefault();
    }

    // MARK: versions

    public List<RankedRelease> Versions(int season, int episode) =>
        (releases.GetValueOrDefault(season) ?? []).Where(r => r.Info.IsRelease(season, episode)).ToList();

    public List<RankedRelease> Packs(int season) => (releases.GetValueOrDefault(season) ?? []).Where(r => r.Info.IsSeasonPack).ToList();

    // MARK: état

    /// Tout ce qu'il faut pour dessiner une saison, calculé une fois par affichage.
    public sealed record Snapshot(int Season, List<int> Numbers, Dictionary<int, EpisodeStatus> Statuses, Dictionary<int, MediaFile> Files,
                                  SeasonPlan Plan, List<RankedRelease> Packs, bool Busy);

    public Snapshot Snap(int season)
    {
        var mine = Files;
        var byEpisode = new Dictionary<int, MediaFile>();
        foreach (var f in mine.Where(f => f.Season == season))
            foreach (var k in EpisodeRules.Owned([f]))
                if (!byEpisode.ContainsKey(k.Episode) || f.InProgress) byEpisode[k.Episode] = f;
        var transfers = Downloads.Transfers(Key, mine).Where(t => t.Season == season).ToList();
        var owned = byEpisode.Keys.Select(e => new EpisodeKey(season, e)).ToHashSet();
        var found = releases.GetValueOrDefault(season);
        var count = new Dictionary<int, int>();
        var downloadable = new HashSet<int>();
        foreach (var r in found ?? [])
        {
            if (r.Info.Episodes is not { } eps) continue;
            foreach (var e in eps.Values)
            {
                count[e] = count.GetValueOrDefault(e) + 1;
                if (r.Score != null) downloadable.Add(e);
            }
        }
        var infos = episodes.GetValueOrDefault(season) ?? [];
        var numbers = infos.Keys.Union(byEpisode.Keys).ToHashSet();
        foreach (var t in transfers) if (t.Episodes is { } r) numbers.UnionWith(r.Values);
        // TMDb muet : au moins les épisodes que l'indexeur connaît
        if (infos.Count == 0) numbers.UnionWith(count.Keys);
        var packs = Packs(season);
        var today = Today();
        var statuses = new Dictionary<int, EpisodeStatus>();
        foreach (var e in numbers)
            statuses[e] = EpisodeRules.Status(season, e, owned, transfers, Tracker.IsSending(Key, season, e),
                                              found == null ? null : count.GetValueOrDefault(e), packs.Count > 0,
                                              infos.GetValueOrDefault(e)?.AirDate, today);
        var busy = transfers.Count > 0 || Tracker.IsSendingSeason(Key, season);
        var plan = new SeasonPlan(statuses, packs.Any(p => p.Score != null), busy, downloadable);
        return new Snapshot(season, numbers.Order().ToList(), statuses, byEpisode, plan, packs, busy);
    }

    public static string Today() => DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// Un groupe « E01E02 » dont un des épisodes est déjà en route ne se propose pas.
    public static bool OverlapsBusy(RankedRelease r, Snapshot snap) =>
        r.Info.Episodes is { } eps ? eps.Values.Any(e => snap.Statuses.GetValueOrDefault(e)?.IsBusy == true) : snap.Busy;

    // MARK: actions

    public RankedRelease? Recommended(int episode, Snapshot snap) =>
        Versions(snap.Season, episode).FirstOrDefault(r => r.Score != null && !OverlapsBusy(r, snap));

    public void DownloadEpisode(int season, int episode)
    {
        var snap = Snap(season);
        if (media is not { } m || snap.Statuses.GetValueOrDefault(episode) is not EpisodeStatus.Available || Recommended(episode, snap) is not { } best) return;
        Tracker.Grab(best, m);
    }

    public void DownloadSeason(int season)
    {
        var snap = Snap(season);
        if (media is not { } m || !snap.Plan.OfferPack || snap.Packs.FirstOrDefault(p => p.Score != null) is not { } best) return;
        Tracker.Grab(best, m);
    }

    public void DownloadMissing(int season)
    {
        var snap = Snap(season);
        if (media is not { } m) return;
        var candidates = (releases.GetValueOrDefault(season) ?? []).Where(r =>
        {
            if (r.Score == null || r.Info.Episodes is not { } eps) return false;
            // rien qui recouvre un épisode déjà là ou déjà en route
            return eps.Values.All(e => snap.Statuses.GetValueOrDefault(e) is not (EpisodeStatus.Owned or { IsBusy: true }));
        }).ToList();
        Tracker.Grab(SeasonPlan.Picks(snap.Plan.Missing, candidates, r => r.Info.Episodes), m);
    }
}
