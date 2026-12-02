namespace Strapontin.Core;

/// Un titre proposé par TMDb (recommandations, découverte, populaires), avec de quoi le classer.
public sealed record TMDbPick(int TmdbId, MediaKind Kind, string Title, int? Year, string Overview, string? PosterPath,
                              string? BackdropPath, List<int> GenreIds, double Vote, int VoteCount, double Popularity,
                              string? Because = null)
{
    public string Id => Media.MakeKey(Kind, TmdbId);
    public TMDbSearchResult AsResult => new(TmdbId, Kind, Title, Year, Overview, PosterPath);
}

/// Réaction à une carte de « Pour toi ».
public enum FeedReaction { Like, Dislike, Seen }

/// Ce qu'on sait des goûts, tout calculé sur cet ordinateur.
public sealed class TasteProfile
{
    /// Poids par genre TMDb (positif : aimé, négatif : rejeté).
    public Dictionary<int, double> Genres { get; } = [];
    /// Poids par décennie (1990, 2000…).
    public Dictionary<int, double> Decades { get; } = [];
    /// Part des séries dans ce qui est regardé (0 = que des films, 1 = que des séries).
    public double SeriesShare { get; set; } = 0.5;

    /// Un signal : un titre de la bibliothèque, vu, en cours, aimé, suivi ou rejeté, avec son poids.
    public sealed record Signal(MediaKind Kind, List<int> GenreIds, int? Year, double Weight);

    /// Poids conseillés : présent dans la bibliothèque 1, en cours 1,5, vu en entier 2, suivi 2, aimé 3, rejeté −3.
    public static TasteProfile Build(IEnumerable<Signal> signals)
    {
        var p = new TasteProfile();
        double series = 0, total = 0;
        foreach (var s in signals)
        {
            foreach (var g in s.GenreIds)
                p.Genres[g] = p.Genres.GetValueOrDefault(g) + s.Weight / Math.Sqrt(Math.Max(1, s.GenreIds.Count));
            if (s.Year is { } y && s.Weight > 0) p.Decades[y / 10 * 10] = p.Decades.GetValueOrDefault(y / 10 * 10) + s.Weight;
            if (s.Weight > 0)
            {
                total += s.Weight;
                if (s.Kind == MediaKind.Tv) series += s.Weight;
            }
        }
        if (total > 0) p.SeriesShare = series / total;
        return p;
    }

    internal double MaxGenre => Genres.Count == 0 ? 0 : Genres.Values.Max(Math.Abs);
}

/// Classement du fil « Pour toi » : fonction pure, testable.
public static class Recommender
{
    /// - candidates : propositions (la même fiche peut venir de plusieurs titres aimés : c'est un bon signe).
    /// - exclude : déjà dans la bibliothèque, déjà vu, déjà refusé, déjà montré.
    /// - discovery : part de cartes « découverte » (hors des genres habituels), 1 sur 6 par défaut.
    public static List<TMDbPick> Rank(IEnumerable<TMDbPick> candidates, TasteProfile profile, ISet<string> exclude, int discovery = 6)
    {
        // regroupe les doublons : combien de titres aimés mènent à celui-ci
        var byKey = new Dictionary<string, (TMDbPick Pick, int Sources)>();
        foreach (var c in candidates.Where(c => !exclude.Contains(c.Id)))
        {
            if (byKey.TryGetValue(c.Id, out var e))
            {
                var p = e.Pick.Because == null ? e.Pick with { Because = c.Because } : e.Pick;
                byKey[c.Id] = (p, e.Sources + (c.Because == null ? 0 : 1));
            }
            else byKey[c.Id] = (c, c.Because == null ? 0 : 1);
        }
        var maxG = Math.Max(1, profile.MaxGenre);
        double Affinity(TMDbPick p) => p.GenreIds.Count == 0 ? 0
            : p.GenreIds.Sum(g => profile.Genres.GetValueOrDefault(g) / maxG) / Math.Sqrt(p.GenreIds.Count);
        double Score((TMDbPick Pick, int Sources) e)
        {
            var p = e.Pick;
            var s = 0.0;
            s += 2.2 * Math.Log(1 + e.Sources);                                   // recommandé par plusieurs titres aimés
            s += 2.0 * Affinity(p);                                               // genres qui plaisent (ou non)
            s += 0.35 * Math.Max(0, p.Vote - 5) * Math.Min(1, p.VoteCount / 300.0); // note TMDb, si elle est fiable
            s += 0.15 * Math.Log(1 + p.Popularity);
            if (p.Year is { } y && profile.Decades.Count > 0 && profile.Decades.Values.Max() is var maxD && maxD > 0)
                s += 0.4 * profile.Decades.GetValueOrDefault(y / 10 * 10) / maxD; // époque préférée
            s += 0.5 * (p.Kind == MediaKind.Tv ? profile.SeriesShare : 1 - profile.SeriesShare);
            return s;
        }
        var pool = byKey.Values.Select(e => (Pick: e.Pick, Score: Score(e), Aff: Affinity(e.Pick)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Pick.Id, StringComparer.Ordinal).ToList();

        // diversité : on évite d'enchaîner le même genre principal ; une carte « découverte » de temps en temps
        var outp = new List<TMDbPick>();
        var recent = new List<int>();
        while (pool.Count > 0)
        {
            var wantDiscovery = discovery > 0 && (outp.Count + 1) % discovery == 0;
            var idx = 0;
            var d = wantDiscovery ? pool.FindIndex(x => x.Aff <= 0.15) : -1;
            if (d >= 0) idx = d;
            else
            {
                var d2 = pool.FindIndex(x =>
                {
                    // pas un troisième du même genre principal d'affilée
                    if (x.Pick.GenreIds.Count == 0) return true;
                    var g = x.Pick.GenreIds[0];
                    var last = recent.TakeLast(2).ToList();
                    return !(last.Count == 2 && last.All(v => v == g));
                });
                if (d2 >= 0) idx = d2;
            }
            var next = pool[idx];
            pool.RemoveAt(idx);
            outp.Add(next.Pick);
            if (next.Pick.GenreIds.Count > 0) recent.Add(next.Pick.GenreIds[0]);
        }
        return outp;
    }
}
