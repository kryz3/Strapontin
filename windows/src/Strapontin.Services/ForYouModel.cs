using Strapontin.Core;

namespace Strapontin.Services;

/// « Pour toi » : un fil de propositions TMDb classées selon les goûts (bibliothèque, temps regardé, streaming,
/// Ma liste, réactions J'aime / Pas pour moi / Déjà vu).
public sealed class ForYouModel : Observable
{
    public static ForYouModel Shared { get; } = new();

    public const string MissingKeyMessage = "Les fiches, Découvrir et la recherche du catalogue demandent une clé TMDb.";

    List<TMDbPick> cards = [];
    bool loading;
    readonly Dictionary<string, Media> details = [];
    Dictionary<string, Stored> reactions = [];
    readonly Dictionary<string, string> downloadState = [];
    string? error;

    public IReadOnlyList<TMDbPick> Cards => cards;
    public bool Loading { get => loading; private set => Set(ref loading, value); }
    public IReadOnlyDictionary<string, Media> Details => details;
    public IReadOnlyDictionary<string, Stored> Reactions => reactions;
    /// Téléchargement lancé depuis une carte : « Envoi… », puis le résultat.
    public IReadOnlyDictionary<string, string> DownloadState => downloadState;
    public string? Error { get => error; set => Set(ref error, value); }

    public sealed record Stored(FeedReaction Reaction, MediaKind Kind, List<int> GenreIds, int? Year, string Title, int TmdbId, double Date);

    const string DefaultsKey = "forYouReactions";
    const string ShownKey = "forYouShown";
    readonly Dictionary<MediaKind, Dictionary<string, int>> genreMaps = [];
    int page = 1;
    HashSet<string> shown = [];
    /// Candidats du dernier passage chez TMDb : chaque ouverture en refait un tirage sans réseau.
    List<TMDbPick> pool = [];
    DateTime? poolAt;
    DateTime? drawnAt;
    int drawId;
    /// Change à chaque tirage : le fil revient en haut.
    public int DrawId { get => drawId; private set => Set(ref drawId, value); }
    Dictionary<string, double> recentShown;

    public static readonly TimeSpan KeepPosition = TimeSpan.FromMinutes(4);

    ForYouModel()
    {
        reactions = Defaults.Get<Dictionary<string, Stored>>(DefaultsKey) ?? [];
        recentShown = Defaults.Get<Dictionary<string, double>>(ShownKey) ?? [];
    }

    static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public TMDbClient? Client()
    {
        var s = AppSettings.Shared;
        return s.EffectiveTMDbKey.Length == 0 ? null : new TMDbClient(s.EffectiveTMDbKey, s.TMDbLanguage, s.OmdbKey);
    }

    // MARK: fil

    public async Task LoadIfNeeded() { if (cards.Count == 0 && !loading) await Rebuild(); }

    public async Task Rebuild()
    {
        if (Client() is not { } c) { Error = MissingKeyMessage; return; }
        Loading = true;
        try
        {
            Error = null;
            page = 1;
            shown = [];
            var t0 = Perf.Now;
            await LoadGenres(c);
            await LoadStreamedDetails(c);
            var profile = CurrentProfile();
            var tasks = new List<Task<List<TMDbPick>>>();
            // titres aimés ou regardés récemment : leurs recommandations, en parallèle
            var seeds = SeedTitles();
            foreach (var s in seeds) tasks.Add(Safe(() => c.Recommendations(s.Kind, s.TmdbId, s.Title)));
            // découverte guidée par les genres préférés, films et séries
            foreach (var kind in new[] { MediaKind.Movie, MediaKind.Tv })
            {
                var top = TopGenres(profile, kind);
                tasks.Add(Safe(() => c.Discover(kind, top)));
            }
            // démarrage à froid : les mieux notés
            if (seeds.Count == 0)
                foreach (var kind in new[] { MediaKind.Movie, MediaKind.Tv }) tasks.Add(Safe(() => c.TopRated(kind)));
            var lists = await Task.WhenAll(tasks);
            await UiThread.Switch();
            pool = lists.SelectMany(x => x).ToList();
            poolAt = DateTime.UtcNow;
            Draw();
            Perf.Log($"pour toi : {cards.Count} cartes", t0);
            if (cards.Count == 0) Error = "Rien à proposer pour l'instant : réessaie dans un moment.";
        }
        finally { Loading = false; }
    }

    static async Task<List<TMDbPick>> Safe(Func<Task<List<TMDbPick>>> f)
    {
        try { return await f(); } catch (Exception) { return []; }
    }

    /// Nouveau tirage sans réseau : même classement, haut du fil mélangé, ce qu'on a vu passer récemment à la fin.
    public void Draw()
    {
        var ranked = Recommender.Rank(pool, CurrentProfile(), Excluded());
        cards = FeedDraw.Order(ranked, x => x.Id, RecentlyShown(), (ulong)Random.Shared.NextInt64());
        shown = cards.Select(x => x.Id).ToHashSet();
        drawnAt = DateTime.UtcNow;
        Raise(nameof(Cards));
        DrawId++;
        Prefetch(cards.FirstOrDefault()?.Id);
    }

    /// À chaque ouverture de l'onglet : un nouveau tirage si on l'a quitté depuis plus de quelques minutes
    /// (juste après, on retrouve sa place) ; les candidats sont redemandés à TMDb au-delà de six heures.
    public async Task RefreshIfStale()
    {
        if (cards.Count == 0) { await LoadIfNeeded(); return; }
        if (loading || DateTime.UtcNow - (drawnAt ?? DateTime.MinValue) <= KeepPosition) return;
        if (DateTime.UtcNow - (poolAt ?? DateTime.MinValue) > TimeSpan.FromHours(6)) await Rebuild(); else Draw();
    }

    /// « Nouvelles suggestions » : tirage immédiat.
    public async Task NewSuggestions()
    {
        if (DateTime.UtcNow - (poolAt ?? DateTime.MinValue) > TimeSpan.FromHours(6)) await Rebuild(); else Draw();
    }

    /// Cartes vues passer : on ne les remontre pas en tête pendant trois jours.
    public void MarkShown(string id)
    {
        if (recentShown.TryGetValue(id, out var at) && Now - at <= 3600) return;
        recentShown[id] = Now;
        var limit = Now - 7 * 86400;
        recentShown = recentShown.Where(kv => kv.Value > limit).ToDictionary();
        Defaults.Set(ShownKey, recentShown);
    }

    HashSet<string> RecentlyShown()
    {
        var limit = Now - 3 * 86400;
        return recentShown.Where(kv => kv.Value > limit).Select(kv => kv.Key).ToHashSet();
    }

    /// Plus de cartes quand on arrive vers la fin du fil.
    public async Task LoadMore()
    {
        if (loading || Client() is not { } c) return;
        Loading = true;
        try
        {
            page++;
            var profile = CurrentProfile();
            var more = new List<TMDbPick>();
            foreach (var kind in new[] { MediaKind.Movie, MediaKind.Tv })
                more.AddRange(await Safe(() => c.Discover(kind, TopGenres(profile, kind), page)));
            await UiThread.Switch();
            pool.AddRange(more);
            var ranked = Recommender.Rank(more, profile, Excluded().Union(shown).ToHashSet());
            cards = [.. cards, .. ranked];
            shown.UnionWith(ranked.Select(x => x.Id));
            Raise(nameof(Cards));
        }
        finally { Loading = false; }
    }

    /// Fiche complète (distribution, durée, logo) de la carte affichée et des deux suivantes ; leurs grands fonds aussi.
    public void Prefetch(string? id)
    {
        if (id == null || Client() is not { } c) return;
        var i = cards.FindIndex(x => x.Id == id);
        if (i < 0) return;
        MarkShown(id);
        foreach (var card in cards.Skip(i).Take(3))
        {
            if (TMDbClient.ImageUrl(card.BackdropPath, "w1280") is { } u) AppHooks.PrefetchImage?.Invoke(u);
            if (details.ContainsKey(card.Id)) continue;
            var key = card.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    var m = await c.Details(card.Kind, card.TmdbId);
                    UiThread.Post(() => { details[key] = m; Raise(nameof(Details)); });
                }
                catch (Exception) { }
            });
        }
        if (i >= cards.Count - 4) _ = LoadMore();
    }

    // MARK: réactions (interface optimiste : la carte change tout de suite)

    public void React(TMDbPick card, FeedReaction r)
    {
        if (reactions.GetValueOrDefault(card.Id)?.Reaction == r && r == FeedReaction.Like)
            reactions.Remove(card.Id);   // J'aime une deuxième fois : on retire
        else
            reactions[card.Id] = new Stored(r, card.Kind, card.GenreIds, card.Year, card.Title, card.TmdbId, Now);
        Save();
        if (r != FeedReaction.Like) cards = cards.Where(x => x.Id != card.Id).ToList();
        // la suite du fil se réordonne avec les nouveaux goûts
        var i = cards.FindIndex(x => x.Id == card.Id);
        if (i < 0) i = 0;
        if (i + 2 < cards.Count)
        {
            var rest = Recommender.Rank(cards.Skip(i + 2), CurrentProfile(), Excluded());
            cards = [.. cards.Take(i + 2), .. rest];
        }
        Raise(nameof(Reactions));
        Raise(nameof(Cards));
    }

    public FeedReaction? Reaction(TMDbPick card) => reactions.GetValueOrDefault(card.Id)?.Reaction;

    /// Télécharger : un film prend sa meilleure version ; une série est suivie et téléchargée en entier.
    public async void Download(TMDbPick card)
    {
        var tracker = TrackerModel.Shared;
        if (Client() is not { } c) return;
        SetDownload(card.Id, "Envoi…");
        try
        {
            var m = details.GetValueOrDefault(card.Id) ?? await c.Details(card.Kind, card.TmdbId);
            await UiThread.Switch();
            if (card.Kind == MediaKind.Tv)
            {
                tracker.Follow(m, backfill: true);
                SetDownload(card.Id, "Suivie, téléchargement lancé");
            }
            else
            {
                var versions = await tracker.Versions(m);
                await UiThread.Switch();
                if (versions.FirstOrDefault(v => v.Score != null) is { } best)
                {
                    tracker.Grab(best, m);
                    SetDownload(card.Id, "Ajouté aux téléchargements");
                }
                else
                {
                    SetDownload(card.Id, versions.Count == 0 ? "Rien à télécharger pour l'instant" : "Aucune version selon tes réglages");
                }
            }
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            SetDownload(card.Id, null);
            Error = e.Message;
        }
    }

    void SetDownload(string id, string? state)
    {
        if (state == null) downloadState.Remove(id); else downloadState[id] = state;
        Raise(nameof(DownloadState));
    }

    // MARK: goûts

    /// Genres TMDb (nom, identifiant), dans l'ordre des goûts puis alphabétique.
    public List<(int Id, string Name)> GenreList(MediaKind kind)
    {
        var p = CurrentProfile();
        return (genreMaps.GetValueOrDefault(kind) ?? []).Select(kv => (Id: kv.Value, Name: kv.Key))
            .OrderByDescending(g => p.Genres.GetValueOrDefault(g.Id))
            .ThenBy(g => g.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    public string? GenreName(int id, MediaKind kind) =>
        (genreMaps.GetValueOrDefault(kind) ?? []).FirstOrDefault(kv => kv.Value == id).Key;

    public async Task EnsureGenres() { if (Client() is { } c) await LoadGenres(c); }

    void Save() => Defaults.Set(DefaultsKey, reactions);

    public async Task LoadGenres(TMDbClient c)
    {
        foreach (var kind in new[] { MediaKind.Movie, MediaKind.Tv })
        {
            if (genreMaps.ContainsKey(kind)) continue;
            Dictionary<string, int> map;
            try { map = await c.GenreIds(kind); } catch (Exception) { map = []; }
            await UiThread.Switch();
            genreMaps[kind] = map;
        }
    }

    /// Titres regardés en streaming (IPTV) : leurs genres comptent dans les goûts comme ceux de la bibliothèque.
    public List<(StreamRecord Record, Media Media)> StreamedTitles()
    {
        var seen = new HashSet<string>();
        var outp = new List<(StreamRecord, Media)>();
        foreach (var r in IPTVStore.Shared.Streams)
        {
            if (r.MediaKey is not { } k || !seen.Add(k)) continue;
            if ((details.GetValueOrDefault(k) ?? LibraryStore.Shared.Media.GetValueOrDefault(k)) is { } m) outp.Add((r, m));
        }
        return outp;
    }

    public async Task LoadStreamedDetails(TMDbClient c)
    {
        var seen = new HashSet<string>();
        foreach (var r in IPTVStore.Shared.Streams.Take(30).ToList())
        {
            if (r.MediaKey is not { } k || !seen.Add(k) || details.ContainsKey(k) || LibraryStore.Shared.Media.ContainsKey(k)
                || TMDbLink.ParseKey(k) is not { } p) continue;
            try
            {
                var m = await c.Details(p.Kind, p.Id);
                await UiThread.Switch();
                details[k] = m;
            }
            catch (Exception) { }
        }
    }

    public List<int> GenreIds(Media m)
    {
        var map = genreMaps.GetValueOrDefault(m.Kind) ?? [];
        return m.Genres.Select(g => map.TryGetValue(g, out var id) ? (int?)id : null).OfType<int>().ToList();
    }

    /// Les signaux : bibliothèque, temps regardé, vus, Ma liste, réactions.
    public TasteProfile CurrentProfile()
    {
        var signals = new List<TasteProfile.Signal>();
        var now = Now;
        foreach (var item in LibraryStore.Shared.Items)
        {
            if (item.Media is not { } m) continue;
            var w = 1.0;
            if (item.AllWatched) w = 2; else if (item.InProgress) w = 1.5;
            if (item.LastPlayed > 0 && now - item.LastPlayed < 30 * 86400) w += 1;   // regardé ce mois-ci
            signals.Add(new(m.Kind, GenreIds(m), m.Year, w));
        }
        var library = LibraryStore.Shared.Items.Where(i => i.Media != null).Select(i => Media.MakeKey(i.Media!.Kind, i.Media.TmdbId)).ToHashSet();
        foreach (var (r, m) in StreamedTitles())
        {
            if (library.Contains(Media.MakeKey(m.Kind, m.TmdbId))) continue;
            var w = 1.5;
            if (now - r.Date < 30 * 86400) w += 1;
            signals.Add(new(m.Kind, GenreIds(m), m.Year, w));
        }
        foreach (var f in TrackerModel.Shared.Follows)
        {
            if (library.Contains(f.Id)) continue;
            if (LibraryStore.Shared.Media.GetValueOrDefault(f.Id) is { } m) signals.Add(new(m.Kind, GenreIds(m), m.Year, 2));
        }
        foreach (var r in reactions.Values)
        {
            var w = r.Reaction == FeedReaction.Like ? 3 : r.Reaction == FeedReaction.Dislike ? -3 : 0.5;
            signals.Add(new(r.Kind, r.GenreIds, r.Year, w));
        }
        return TasteProfile.Build(signals);
    }

    public List<int> TopGenres(TasteProfile p, MediaKind kind, int count = 3)
    {
        var valid = (genreMaps.GetValueOrDefault(kind) ?? []).Values.ToHashSet();
        return p.Genres.Where(kv => kv.Value > 0 && (valid.Count == 0 || valid.Contains(kv.Key)))
            .OrderByDescending(kv => kv.Value).Take(count).Select(kv => kv.Key).ToList();
    }

    public sealed record Seed(MediaKind Kind, int TmdbId, string Title);

    /// Titres de départ : J'aime récents, puis ce qui a été regardé récemment, puis le reste de la bibliothèque.
    public List<Seed> SeedTitles()
    {
        var outp = new List<Seed>();
        var seen = new HashSet<string>();
        foreach (var r in reactions.Values.Where(r => r.Reaction == FeedReaction.Like).OrderByDescending(r => r.Date).Take(4))
            if (seen.Add(Media.MakeKey(r.Kind, r.TmdbId))) outp.Add(new(r.Kind, r.TmdbId, r.Title));
        foreach (var (_, m) in StreamedTitles().Take(3))
        {
            if (outp.Count >= 6) break;
            if (seen.Add(Media.MakeKey(m.Kind, m.TmdbId))) outp.Add(new(m.Kind, m.TmdbId, m.Title));
        }
        var items = LibraryStore.Shared.Items.Where(i => i.Media != null)
            .OrderByDescending(i => i.LastPlayed + (i.AllWatched ? 86400 * 7 : 0)).ThenByDescending(i => i.Added);
        foreach (var i in items)
        {
            if (outp.Count >= 8) break;
            var m = i.Media!;
            if (seen.Add(Media.MakeKey(m.Kind, m.TmdbId))) outp.Add(new(m.Kind, m.TmdbId, m.Title));
        }
        return outp;
    }

    /// Ce qu'on ne propose pas : déjà là, déjà vu, refusé, suivi.
    public HashSet<string> Excluded()
    {
        var outp = LibraryStore.Shared.Media.Keys.ToHashSet();
        outp.UnionWith(reactions.Where(kv => kv.Value.Reaction != FeedReaction.Like).Select(kv => kv.Key));
        outp.UnionWith(TrackerModel.Shared.Follows.Select(f => f.Id));
        return outp;
    }
}
