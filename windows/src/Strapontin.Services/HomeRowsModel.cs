using Strapontin.Core;

namespace Strapontin.Services;

/// Rangées personnalisées de l'Accueil, tirées du profil de goûts de « Pour toi » :
/// « Parce que tu as regardé… », « Tes genres », « Avec … », nouveaux épisodes, streaming, pépites, films courts,
/// puis une rangée par genre préféré. Les candidats viennent de TMDb (en cache six heures) ; chaque ouverture de
/// l'Accueil en refait un tirage sans réseau (ordre des rangées, haut de chaque rangée).
public sealed class HomeRowsModel : Observable
{
    public static HomeRowsModel Shared { get; } = new();

    List<HomeRows.Row> rows = [];
    bool loading;
    List<(int Id, string Name)> genreTiles = [];

    public IReadOnlyList<HomeRows.Row> Rows => rows;
    public bool Loading { get => loading; private set => Set(ref loading, value); }
    /// Tuiles « Parcourir par genre » (films), dans l'ordre des goûts.
    public IReadOnlyList<(int Id, string Name)> GenreTiles => genreTiles;

    readonly Dictionary<string, HomeRows.Row> raw = [];
    List<string> order = [];
    DateTime? fetchedAt, drawnAt;
    ulong seed = (ulong)Random.Shared.NextInt64();
    /// Titres déjà sur la page au-dessus (rangée « Pour toi ») : pas répétés dessous.
    public HashSet<string> Taken { get; set; } = [];

    sealed record Spec(string Id, string Title, HomeRows.Tier Tier, Func<Task<List<TMDbSearchResult>>> Load, bool KeepOwned = false, int? Minimum = null);

    /// À l'ouverture de l'Accueil : les candidats au besoin, sinon un nouveau tirage (pas juste après une visite).
    public async Task Appear()
    {
        if (fetchedAt == null || DateTime.UtcNow - fetchedAt > TimeSpan.FromHours(6)) await Fetch();
        else if (DateTime.UtcNow - (drawnAt ?? DateTime.MinValue) > ForYouModel.KeepPosition)
        {
            seed = (ulong)Random.Shared.NextInt64();
            Assemble();
        }
    }

    async Task Fetch()
    {
        var fy = ForYouModel.Shared;
        if (loading || fy.Client() is not { } c) return;
        Loading = true;
        try
        {
            var t0 = Perf.Now;
            await fy.EnsureGenres();
            await fy.LoadStreamedDetails(c);
            await UiThread.Switch();
            seed = (ulong)Random.Shared.NextInt64();
            var specs = MakeSpecs(c);
            order = specs.Select(s => s.Id).ToList();
            foreach (var k in raw.Keys.Where(k => !order.Contains(k)).ToList()) raw.Remove(k);
            genreTiles = fy.GenreList(MediaKind.Movie);
            Raise(nameof(GenreTiles));
            // chaque rangée s'affiche dès qu'elle arrive
            var pending = specs.Select(async s =>
            {
                List<TMDbSearchResult> items;
                try { items = await s.Load(); } catch (Exception) { items = []; }
                await UiThread.Switch();
                raw[s.Id] = new HomeRows.Row(s.Id, s.Title, items, s.Tier, s.KeepOwned, s.Minimum);
                Assemble();
            }).ToList();
            await Task.WhenAll(pending);
            await UiThread.Switch();
            fetchedAt = DateTime.UtcNow;
            Perf.Log($"accueil : {rows.Count} rangées personnalisées", t0);
        }
        finally { Loading = false; }
    }

    void Assemble()
    {
        var fy = ForYouModel.Shared;
        var exclude = fy.Excluded();
        // ce qu'on a fini en streaming compte comme vu
        foreach (var r in IPTVStore.Shared.Streams)
            if (r.MediaKey is { } k && TitleKey.FromId(k) is { } t && Watch.Point(t)?.Watched == true) exclude.Add(k);
        var list = order.Select(id => raw.GetValueOrDefault(id)).OfType<HomeRows.Row>().ToList();
        if (StreamingRow(list, exclude) is { } s) list.Add(s);
        rows = HomeRows.Assemble(list, exclude, Taken, seed);
        drawnAt = DateTime.UtcNow;
        Raise(nameof(Rows));
    }

    /// « Dispo en streaming chez toi » : parmi tous les candidats, ceux que la playlist propose (recherche locale).
    static HomeRows.Row? StreamingRow(List<HomeRows.Row> list, HashSet<string> exclude)
    {
        if (IPTVStore.Shared.VodLookup.Refs.Count == 0) return null;
        var seen = new HashSet<string>();
        var pool = list.Where(r => !r.KeepOwned).SelectMany(r => r.Items).Concat(ForYouModel.Shared.Cards.Select(c => c.AsResult));
        var found = pool.Where(r =>
        {
            var k = HomeRows.Key(r);
            if (exclude.Contains(k) || !seen.Add(k)) return false;
            return IPTVVOD.Find(r.Kind, r.Id, [r.Title], r.Year).Count > 0;
        }).ToList();
        return new HomeRows.Row("streaming", "Dispo en streaming chez toi", found, HomeRows.Tier.Mixed);
    }

    static List<TMDbSearchResult> Res(IEnumerable<TMDbPick> p) => p.Select(x => x.AsResult).ToList();

    static async Task<List<T>> Try<T>(Func<Task<List<T>>> f)
    {
        try { return await f(); } catch (Exception) { return []; }
    }

    List<Spec> MakeSpecs(TMDbClient c)
    {
        var fy = ForYouModel.Shared;
        var profile = fy.CurrentProfile();
        var specs = new List<Spec>();

        // nouveaux épisodes des séries qu'on a ou qu'on suit (dernier épisode diffusé il y a moins d'un mois)
        var series = new List<TMDbSearchResult>();
        var seenSeries = new HashSet<int>();
        foreach (var item in LibraryStore.Shared.Items.OrderByDescending(i => i.LastPlayed))
            if (item.Media is { Kind: MediaKind.Tv } m && seenSeries.Add(m.TmdbId))
                series.Add(new TMDbSearchResult(m.TmdbId, MediaKind.Tv, m.Title, m.Year, "", m.PosterPath));
        foreach (var f in TrackerModel.Shared.Follows.Reverse())
            if (f.Kind == MediaKind.Tv && seenSeries.Add(f.TmdbId))
                series.Add(new TMDbSearchResult(f.TmdbId, MediaKind.Tv, f.Title, f.Year, "", f.PosterPath));
        if (series.Count > 0)
        {
            var list = series.Take(40).ToList();
            specs.Add(new Spec("new-episodes", "Nouveaux épisodes de tes séries", HomeRows.Tier.Top, async () =>
            {
                var cut = DateTime.Now.AddDays(-30).ToString("yyyy-MM-dd");
                var today = DateTime.Now.ToString("yyyy-MM-dd");
                var found = await Task.WhenAll(list.Select(async s =>
                {
                    try
                    {
                        var a = await c.LastAired(s.Id);
                        return a is { } x && string.CompareOrdinal(x.Date, cut) >= 0 && string.CompareOrdinal(x.Date, today) <= 0 ? (s, x.Date) : ((TMDbSearchResult, string)?)null;
                    }
                    catch (Exception) { return null; }
                }));
                return found.OfType<(TMDbSearchResult, string)>().OrderByDescending(x => x.Item2, StringComparer.Ordinal).Select(x => x.Item1).ToList();
            }, KeepOwned: true, Minimum: 1));
        }

        // « Parce que tu as regardé … » : les deux titres de départ les plus récents
        var likes = fy.Reactions.Where(kv => kv.Value.Reaction == FeedReaction.Like).Select(kv => kv.Key).ToHashSet();
        foreach (var s in fy.SeedTitles().Take(2))
        {
            var key = Media.MakeKey(s.Kind, s.TmdbId);
            var verb = likes.Contains(key) ? "aimé" : (Watched(key) ? "regardé" : "dans ta bibliothèque");
            var title = verb == "dans ta bibliothèque" ? $"Si tu aimes {s.Title}" : $"Parce que tu as {verb} {s.Title}";
            specs.Add(new Spec($"because-{key}", title, HomeRows.Tier.Mixed, async () => Res(await Try(() => c.Recommendations(s.Kind, s.TmdbId, s.Title)))));
        }

        // tes genres : les trois dominants, films et séries mêlés
        var topMovie = fy.TopGenres(profile, MediaKind.Movie);
        var topTV = fy.TopGenres(profile, MediaKind.Tv);
        if (topMovie.Count > 0)
        {
            var names = topMovie.Select(g => fy.GenreName(g, MediaKind.Movie)).OfType<string>().ToList();
            var label = names.Count > 1 ? string.Join(", ", names.SkipLast(1)) + " et " + names[^1] : string.Concat(names);
            specs.Add(new Spec("tastes", $"Tes genres : {label}", HomeRows.Tier.Mixed, async () =>
            {
                var m = Try(() => c.Discover(MediaKind.Movie, new DiscoverQuery { Genres = topMovie, Page = 2 }));
                var t = Try(() => c.Discover(MediaKind.Tv, new DiscoverQuery { Genres = topTV }));
                var a = Res(await m);
                var b = Res(await t);
                var mixed = a.Zip(b).SelectMany(x => new[] { x.First, x.Second }).ToList();
                return [.. mixed, .. a.Skip(b.Count), .. b.Skip(a.Count)];
            }));
        }

        // avec … : les têtes d'affiche qui reviennent dans ce qu'on regarde
        var casts = new List<(List<CastMember>, double)>();
        foreach (var item in LibraryStore.Shared.Items)
            if (item.Media?.Cast is { } cast) casts.Add((cast, item.AllWatched ? 2 : item.InProgress ? 1.5 : 1));
        foreach (var (_, m) in fy.StreamedTitles()) if (m.Cast is { } cast) casts.Add((cast, 1.5));
        foreach (var p in HomeRows.FrequentPeople(casts).Take(2))
        {
            var pid = p.Person.Id;
            specs.Add(new Spec($"person-{pid}", $"Avec {p.Person.Name}", HomeRows.Tier.Mixed, () => Try(() => c.KnownFor(pid))));
        }

        var anyTaste = (topMovie.Count == 0 ? [18, 35, 53] : topMovie).Take(4).ToList();
        specs.Add(new Spec("gems", "Pépites : très bien notées, moins connues", HomeRows.Tier.Mixed, async () =>
        {
            var p1 = Try(() => c.Discover(MediaKind.Movie, new DiscoverQuery { Genres = anyTaste, Sort = DiscoverQuery.SortOrder.Rated, MinVotes = 300, MinRating = 7.3 }));
            var p2 = Try(() => c.Discover(MediaKind.Movie, new DiscoverQuery { Genres = anyTaste, Sort = DiscoverQuery.SortOrder.Rated, MinVotes = 300, MinRating = 7.3, Page = 2 }));
            return Res(HomeRows.Gems([.. await p1, .. await p2]));
        }));
        specs.Add(new Spec("short", "Courts : moins de 1 h 40", HomeRows.Tier.Mixed, async () =>
            Res(await Try(() => c.Discover(MediaKind.Movie, new DiscoverQuery { Genres = anyTaste, MaxRuntime = 100 })))));

        // rangées par genre, les préférés d'abord (au démarrage : les genres les plus courants)
        var movieGenres = fy.TopGenres(profile, MediaKind.Movie, 4);
        foreach (var g in movieGenres.Count == 0 ? [28, 35, 18, 53] : movieGenres)
        {
            if (fy.GenreName(g, MediaKind.Movie) is not { } name) continue;
            specs.Add(new Spec($"genre-movie-{g}", $"Films · {name}", HomeRows.Tier.Genre, async () =>
                Res(await Try(() => c.Discover(MediaKind.Movie, new DiscoverQuery { Genres = [g] })))));
        }
        foreach (var g in fy.TopGenres(profile, MediaKind.Tv, 2))
        {
            if (fy.GenreName(g, MediaKind.Tv) is not { } name) continue;
            specs.Add(new Spec($"genre-tv-{g}", $"Séries · {name}", HomeRows.Tier.Genre, async () =>
                Res(await Try(() => c.Discover(MediaKind.Tv, new DiscoverQuery { Genres = [g] })))));
        }
        return specs;
    }

    static bool Watched(string key)
    {
        if (LibraryStore.Shared.Items.FirstOrDefault(i => i.Media != null && Media.MakeKey(i.Media.Kind, i.Media.TmdbId) == key) is { } item)
            return item.LastPlayed > 0;
        return IPTVStore.Shared.Streams.Any(s => s.MediaKey == key);
    }
}
