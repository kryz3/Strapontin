namespace Strapontin.Core;

public readonly record struct EpisodeKey(int Season, int Episode) : IComparable<EpisodeKey>
{
    public int CompareTo(EpisodeKey o) => Season != o.Season ? Season.CompareTo(o.Season) : Episode.CompareTo(o.Episode);
    public static bool operator <(EpisodeKey a, EpisodeKey b) => a.CompareTo(b) < 0;
    public static bool operator >(EpisodeKey a, EpisodeKey b) => a.CompareTo(b) > 0;
    public static bool operator <=(EpisodeKey a, EpisodeKey b) => a.CompareTo(b) <= 0;
    public static bool operator >=(EpisodeKey a, EpisodeKey b) => a.CompareTo(b) >= 0;
    public override string ToString() => $"S{Season:00}E{Episode:00}";
}

/// Une série ou un film que l'app surveille sur l'indexeur.
public sealed class Follow
{
    public string Id => Media.MakeKey(Kind, TmdbId);
    public MediaKind Kind { get; set; }
    public int TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public int? TvdbId { get; set; }
    public string Title { get; set; } = "";               // titre TMDb (français)
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? PosterPath { get; set; }
    /// Séries : on ne prend que les épisodes à partir de cette saison (les nouveautés, pas tout l'historique).
    public int FromSeason { get; set; } = 1;
    public double Added { get; set; }
    /// Qualité propre à ce suivi (null = celle des réglages).
    public QualityChoice? Quality { get; set; }

    public Follow() { }

    public Follow(Media media, int fromSeason = 1)
    {
        Kind = media.Kind; TmdbId = media.TmdbId; ImdbId = media.ImdbId; TvdbId = media.TvdbId;
        Title = media.Title; OriginalTitle = media.OriginalTitle; Year = media.Year; PosterPath = media.PosterPath;
        FromSeason = fromSeason; Added = Clock.Now;
    }

    public List<string> Titles => new[] { Title, OriginalTitle }.OfType<string>().ToList();

    public Follow Clone() => (Follow)MemberwiseClone();
}

/// Ce qu'on a déjà envoyé au moteur de téléchargement, pour ne pas le reprendre au prochain passage.
public sealed record GrabRecord
{
    /// Fiche concernée (clé TMDb, « movie:123 »), suivie ou téléchargée depuis sa fiche ; vide si envoi depuis la recherche brute.
    public string FollowId { get; init; } = "";
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public string? InfoHash { get; init; }
    public string Release { get; init; } = "";
    public double Date { get; init; }
}

public sealed record GrabDecision(Follow Follow, TorznabItem Item, ReleaseInfo Info);

/// Décide quoi télécharger dans un lot de résultats (flux des nouveautés ou recherche ciblée).
/// Fonction pure : pas de réseau, testable.
public static class AutoGrab
{
    /// - owned : épisodes déjà sur le disque, par fiche
    /// - ownedMovies : fiches de films déjà présentes
    public static List<GrabDecision> Decide(IReadOnlyList<TorznabItem> items, IReadOnlyList<Follow> follows,
                                            IReadOnlyDictionary<string, HashSet<EpisodeKey>> owned, ISet<string> ownedMovies,
                                            IReadOnlyList<GrabRecord> history, GrabPreferences globalPrefs,
                                            IReadOnlyDictionary<string, SeriesStyle>? styles = null,
                                            IReadOnlyDictionary<string, List<ReleaseLanguage>>? languages = null)
    {
        styles ??= new Dictionary<string, SeriesStyle>();
        languages ??= new Dictionary<string, List<ReleaseLanguage>>();
        var grabbedHashes = history.Select(h => h.InfoHash?.ToLowerInvariant()).OfType<string>().ToHashSet();
        var candidates = items.Where(i => !grabbedHashes.Contains((i.InfoHash ?? "").ToLowerInvariant())).ToList();
        var outp = new List<GrabDecision>();

        foreach (var f in follows)
        {
            var mine = candidates.Where(c => Matches(c, f)).ToList();
            if (mine.Count == 0) continue;
            var prefs = globalPrefs.Overriding(f.Quality);
            // une langue choisie pour ce titre passe avant celle des préférences
            if (languages.TryGetValue(f.Id, out var l)) prefs = prefs with { Languages = l };
            // une qualité choisie pour cette série passe avant celle de ses épisodes déjà là
            var style = f.Quality == null ? styles.GetValueOrDefault(f.Id) : null;

            if (f.Kind == MediaKind.Movie)
            {
                if (ownedMovies.Contains(f.Id) || history.Any(h => h.FollowId == f.Id)) continue;
                if (ReleasePicker.Best(mine, prefs, style, i => i.Season == null && YearOk(i.Year, f.Year)) is { } b)
                    outp.Add(new GrabDecision(f, b.Item, b.Info));
                continue;
            }

            var have = owned.TryGetValue(f.Id, out var o) ? new HashSet<EpisodeKey>(o) : [];
            foreach (var h in history.Where(h => h.FollowId == f.Id))
            {
                if (h.Season is { } s && h.Episode is { } e)
                {
                    have.Add(new EpisodeKey(s, e));
                    foreach (var x in (ReleaseInfo.Parse(h.Release).Episodes ?? new IntRange(e, e)).Values) have.Add(new EpisodeKey(s, x));
                }
                if (h.Season is { } s2 && h.Episode == null) have.Add(new EpisodeKey(s2, 0));   // saison complète prise
            }
            // épisodes, un par (saison, épisode)
            var wanted = mine.Select(it =>
            {
                var i = ReleaseInfo.Parse(it.ReleaseName);
                if (i.Season is not { } s || i.Episode is not { } e || s < f.FromSeason) return (EpisodeKey?)null;
                var k = new EpisodeKey(s, e);
                return have.Contains(k) || have.Contains(new EpisodeKey(s, 0)) ? null : k;
            }).OfType<EpisodeKey>().ToHashSet();
            var taken = new HashSet<EpisodeKey>();
            foreach (var k in wanted.Order())
            {
                if (taken.Contains(k)) continue;
                var b = ReleasePicker.Best(mine, prefs, style, r =>
                    r.Season == k.Season && r.Episode == k.Episode
                    // pas un groupe (E03E04) dont un épisode est déjà là ou en route
                    && (r.Episodes ?? new IntRange(k.Episode, k.Episode)).Values.All(x => !have.Contains(new EpisodeKey(k.Season, x))));
                if (b is { } bb)
                {
                    outp.Add(new GrabDecision(f, bb.Item, bb.Info));
                    foreach (var x in (bb.Info.Episodes ?? new IntRange(k.Episode, k.Episode)).Values) taken.Add(new EpisodeKey(k.Season, x));
                }
            }
            // saisons complètes : seulement si on n'a encore aucun épisode de cette saison
            var packSeasons = mine.Select(it =>
            {
                var i = ReleaseInfo.Parse(it.ReleaseName);
                if (!i.IsSeasonPack || i.Season is not { } s || s < f.FromSeason || have.Any(h => h.Season == s) || wanted.Any(w => w.Season == s))
                    return (int?)null;
                return s;
            }).OfType<int>().ToHashSet();
            foreach (var s in packSeasons.Order())
                if (ReleasePicker.Best(mine, prefs, style, i => i.IsSeasonPack && i.Season == s) is { } b)
                    outp.Add(new GrabDecision(f, b.Item, b.Info));
        }
        return outp;
    }

    /// Le résultat concerne-t-il cette fiche ? Identifiant d'abord, sinon titre.
    public static bool Matches(TorznabItem it, Follow f)
    {
        // beaucoup d'indexeurs donnent le tmdbid aussi pour les séries ; la catégorie dit s'il s'agit
        // d'un id de film ou de série (les deux numérotations se recouvrent)
        if (it.TmdbId is { } t && KindOf(it) is { } k) return k == f.Kind && t == f.TmdbId;
        if (it.TmdbId is { } t2 && f.Kind == MediaKind.Movie) return t2 == f.TmdbId;
        if (it.ImdbId is { } i && f.ImdbId is { } fi) return i == fi;
        var info = ReleaseInfo.Parse(it.ReleaseName);
        if ((info.Season != null) != (f.Kind == MediaKind.Tv)) return false;
        // même titre mais autre œuvre (Shōgun de 1980 / de 2024…) : l'année dans le nom tranche.
        // Série : une saison récente peut porter une année plus tardive, jamais plus ancienne que la série.
        if (info.Year is { } y && f.Year is { } fy)
        {
            // saison 1 : l'année du nom est celle de la série (One Piece 2023 n'est pas One Piece 1999)
            if (f.Kind == MediaKind.Tv && info.Season != 1) { if (y < fy - 1) return false; }
            else if (!YearOk(y, fy)) return false;
        }
        var names = new[] { info.Title, it.SiteTitle }.OfType<string>();
        return names.Any(n => f.Titles.Any(ft => ReleasePicker.SameTitle(n, ft)));
    }

    /// Film ou série d'après les catégories Torznab (2xxx films, 5xxx séries).
    internal static MediaKind? KindOf(TorznabItem it)
    {
        if (it.Categories.Any(c => c is >= 2000 and < 3000)) return MediaKind.Movie;
        if (it.Categories.Any(c => c is >= 5000 and < 6000)) return MediaKind.Tv;
        return null;
    }

    internal static bool YearOk(int? a, int? b) => a is not { } x || b is not { } y || Math.Abs(x - y) <= 1;
}
