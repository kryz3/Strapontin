namespace Strapontin.Core;

/// Générateur pseudo-aléatoire à graine (SplitMix64) : le même tirage pour une même graine, testable.
public struct SeededRandom(ulong seed)
{
    ulong state = unchecked(seed + 0x9E3779B97F4A7C15);

    public ulong Next()
    {
        unchecked
        {
            state += 0x9E3779B97F4A7C15;
            var z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            return z ^ (z >> 31);
        }
    }

    /// Réel dans [0, 1).
    public double NextDouble() => (Next() >> 11) * (1.0 / (1UL << 53));

    public int NextInt(int upperExclusive) => (int)(Next() % (ulong)upperExclusive);

    public void Shuffle<T>(IList<T> list)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = NextInt(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}

/// Rangées personnalisées de l'Accueil : assemblage pur (dédoublonnage, exclusions, ordre qui varie), testable.
public static class HomeRows
{
    /// Place dans l'Accueil : 0 = toujours en tête dans l'ordre donné, 1 = mélangées à chaque ouverture,
    /// 2 = rangées par genre, à la suite, dans l'ordre des goûts.
    public enum Tier { Top = 0, Mixed = 1, Genre = 2 }

    public sealed record Row(string Id, string Title, List<TMDbSearchResult> Items, Tier Tier, bool KeepOwned = false, int? Minimum = null);

    public static string Key(TMDbSearchResult r) => Media.MakeKey(r.Kind, r.Id);

    /// - rows : rangées candidates, dans l'ordre souhaité à l'intérieur de chaque niveau.
    /// - exclude : déjà vu, déjà là, refusé (clés « movie:ID »).
    /// - taken : titres déjà montrés plus haut sur la page (la rangée « Pour toi »), à ne pas répéter.
    /// - seed : change à chaque ouverture ; l'ordre des rangées mélangées et le haut de chaque rangée en dépendent.
    public static List<Row> Assemble(IReadOnlyList<Row> rows, ISet<string> exclude, ISet<string>? taken, ulong seed,
                                     int minItems = 6, int maxItems = 20, int jitter = 5)
    {
        var rng = new SeededRandom(seed);
        var top = rows.Where(r => r.Tier == Tier.Top).ToList();
        var mixed = rows.Where(r => r.Tier == Tier.Mixed).ToList();
        rng.Shuffle(mixed);
        var genre = rows.Where(r => r.Tier == Tier.Genre).ToList();
        var seen = new HashSet<string>(taken ?? new HashSet<string>());
        var outp = new List<Row>();
        foreach (var row in top.Concat(mixed).Concat(genre))
        {
            var items = new List<TMDbSearchResult>();
            var keys = new HashSet<string>();
            foreach (var r in row.Items)
            {
                var k = Key(r);
                if (!keys.Add(k) || seen.Contains(k) || (!row.KeepOwned && exclude.Contains(k))) continue;
                items.Add(r);
            }
            if (items.Count < (row.Minimum ?? minItems)) continue;
            items = ShuffleNear(items.Take(maxItems + jitter).ToList(), jitter, ref rng).Take(maxItems).ToList();
            foreach (var i in items) seen.Add(Key(i));
            outp.Add(row with { Items = items });
        }
        return outp;
    }

    /// Mélange léger : chaque élément peut avancer ou reculer d'environ `jitter` places, le haut reste le haut.
    public static List<T> ShuffleNear<T>(IReadOnlyList<T> items, int jitter, ref SeededRandom rng)
    {
        if (jitter <= 0) return items.ToList();
        var keyed = new List<(double, T)>(items.Count);
        for (var i = 0; i < items.Count; i++) keyed.Add((i + rng.NextDouble() * jitter, items[i]));
        return keyed.OrderBy(x => x.Item1).Select(x => x.Item2).ToList();
    }

    /// Pépites : bien notées et peu connues. On garde la moitié la moins populaire, la mieux notée d'abord.
    public static List<TMDbPick> Gems(IEnumerable<TMDbPick> picks, double minVote = 7.3, int minVotes = 300)
    {
        var good = picks.Where(p => p.Vote >= minVote && p.VoteCount >= minVotes).ToList();
        if (good.Count == 0) return [];
        var pops = good.Select(p => p.Popularity).Order().ToList();
        var median = pops[(pops.Count - 1) / 2];
        return good.Where(p => p.Popularity <= median).OrderByDescending(p => p.Vote).ToList();
    }

    /// Les personnes qui reviennent le plus dans ce qu'on regarde (têtes d'affiche seulement) ; au moins deux titres.
    public static List<(CastMember Person, double Score)> FrequentPeople(IEnumerable<(List<CastMember> Cast, double Weight)> casts,
                                                                         int billing = 4, int minTitles = 2)
    {
        var score = new Dictionary<int, double>();
        var count = new Dictionary<int, int>();
        var who = new Dictionary<int, CastMember>();
        foreach (var (cast, w) in casts)
            foreach (var c in cast.Take(billing))
            {
                score[c.Id] = score.GetValueOrDefault(c.Id) + w;
                count[c.Id] = count.GetValueOrDefault(c.Id) + 1;
                who.TryAdd(c.Id, c);
            }
        return score.Where(kv => count.GetValueOrDefault(kv.Key) >= minTitles)
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
            .Select(kv => (who[kv.Key], kv.Value)).ToList();
    }
}

/// Nouveau tirage du fil « Pour toi » : le classement reste, mais chaque ouverture mélange un peu le haut du fil
/// et repousse à la fin ce qu'on a vu passer récemment.
public static class FeedDraw
{
    public static List<T> Order<T>(IReadOnlyList<T> ranked, Func<T, string> id, ISet<string> recent, ulong seed, int jitter = 6)
    {
        var rng = new SeededRandom(seed);
        var fresh = ranked.Where(x => !recent.Contains(id(x))).ToList();
        var old = ranked.Where(x => recent.Contains(id(x))).ToList();
        return HomeRows.ShuffleNear(fresh, jitter, ref rng).Concat(HomeRows.ShuffleNear(old, jitter, ref rng)).ToList();
    }
}

/// « Titres similaires » d'une fiche : recommandations d'abord, puis titres similaires bien notés ; sans doublon,
/// sans le titre lui-même ni ce qu'on a refusé.
public static class SimilarTitles
{
    public static List<TMDbPick> Merge(IEnumerable<TMDbPick> recommendations, IEnumerable<TMDbPick> similar, string selfKey,
                                       ISet<string> refused, int limit = 24)
    {
        var seen = new HashSet<string> { selfKey };
        var outp = new List<TMDbPick>();
        var goodSimilar = similar.Where(p => p.VoteCount >= 50 && p.Vote >= 6);
        foreach (var p in recommendations.Concat(goodSimilar))
        {
            if (refused.Contains(p.Id) || p.PosterPath == null) continue;
            if (seen.Add(p.Id)) outp.Add(p);
            if (outp.Count == limit) break;
        }
        return outp;
    }
}
