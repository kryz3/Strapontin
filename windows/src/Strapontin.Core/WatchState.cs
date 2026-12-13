namespace Strapontin.Core;

/// Le titre regardé, quelle que soit la source (fichier, streaming, torrent) : un film, ou un épisode d'une série TMDb.
/// Progression, « vu », historique et « À suivre » s'y rattachent, jamais à la source.
public readonly record struct TitleKey
{
    public MediaKind Kind { get; }
    public int TmdbId { get; }
    public EpisodeKey? Episode { get; }

    public TitleKey(MediaKind kind, int tmdbId, EpisodeKey? episode = null)
    {
        Kind = kind; TmdbId = tmdbId; Episode = kind == MediaKind.Tv ? episode : null;
    }

    /// « movie:603 », « tv:1399:2:5 ».
    public string Id => Episode is { } e ? $"{Kind.Raw()}:{TmdbId}:{e.Season}:{e.Episode}" : $"{Kind.Raw()}:{TmdbId}";
    /// La fiche (film ou série) : « tv:1399 ».
    public string MediaKey => $"{Kind.Raw()}:{TmdbId}";

    public static TitleKey? FromId(string id)
    {
        var p = id.Split(':');
        if (p.Length < 2 || MediaKindExt.Parse(p[0]) is not { } kind || !int.TryParse(p[1], out var t)) return null;
        if (p.Length == 4 && int.TryParse(p[2], out var s) && int.TryParse(p[3], out var e)) return new TitleKey(kind, t, new EpisodeKey(s, e));
        return new TitleKey(kind, t);
    }

    public override string ToString() => Id;
}

/// Où en est un titre : position, durée, date (s depuis 1970), vu.
public sealed record WatchPoint(double Position, double Duration, double Date, bool Watched)
{
    /// Commencé, pas fini : à reprendre.
    public bool InProgress => !Watched && Position > 30 && (Duration <= 0 || Position < Duration * 0.95);
    public double Fraction => Duration > 0 ? Math.Min(1, Position / Duration) : 0;
}

public static class WatchMerge
{
    /// Le point le plus récent, quelle que soit la source.
    public static WatchPoint? Latest(params WatchPoint?[] points) => points.OfType<WatchPoint>().MaxBy(p => p.Date);

    /// Position de reprise : celle du point le plus récent, 0 s'il est vu ou à peine commencé.
    public static double Resume(params WatchPoint?[] points) =>
        points.OfType<WatchPoint>().MaxBy(p => p.Date) is { InProgress: true } p ? p.Position : 0;
}

/// Enchaînement d'épisodes d'une source à l'autre (S1E10 en fichier → S2E1 en streaming, E4 en streaming au milieu de
/// fichiers…). Par défaut la meilleure source : le fichier, puis le streaming ; sans source : à télécharger.
public static class CrossSource
{
    public abstract record Source
    {
        public sealed record FileSource(string Path) : Source;
        public sealed record Stream(string Url) : Source;
    }

    /// Fusionne les sources d'un épisode : le fichier l'emporte.
    public static Dictionary<EpisodeKey, Source> Sources(IReadOnlyDictionary<EpisodeKey, string> files, IReadOnlyDictionary<EpisodeKey, string> streams)
    {
        var outp = streams.ToDictionary(kv => kv.Key, kv => (Source)new Source.Stream(kv.Value));
        foreach (var (k, p) in files) outp[k] = new Source.FileSource(p);
        return outp;
    }

    /// L'épisode suivant : le premier après `current` parmi ceux qu'on connaît (TMDb, déjà diffusés) ou qu'une source a.
    /// Renvoie sa source, ou null s'il faut le télécharger.
    public static (EpisodeKey Key, Source? Source)? Next(EpisodeKey current, IEnumerable<EpisodeKey> known, IReadOnlyDictionary<EpisodeKey, Source> sources)
    {
        var candidates = known.Where(k => k.Season > 0).Concat(sources.Keys.Where(k => k.Season > 0)).ToHashSet();
        var after = candidates.Where(k => k > current).ToList();
        if (after.Count == 0) return null;
        var k = after.Min();
        return (k, sources.GetValueOrDefault(k));
    }

    /// L'épisode d'avant qu'une source peut lire.
    public static (EpisodeKey Key, Source Source)? Previous(EpisodeKey current, IReadOnlyDictionary<EpisodeKey, Source> sources)
    {
        var before = sources.Keys.Where(k => k < current && k.Season > 0).ToList();
        if (before.Count == 0) return null;
        var k = before.Max();
        return (k, sources[k]);
    }

    /// « À suivre » d'une série : l'épisode commencé le plus récent, sinon le suivant du dernier vu.
    public static (EpisodeKey Key, double Resume)? UpNext(IReadOnlyDictionary<EpisodeKey, WatchPoint> watch, IEnumerable<EpisodeKey> known,
                                                          IReadOnlyDictionary<EpisodeKey, Source> sources)
    {
        if (watch.Count == 0) return null;
        var last = watch.MaxBy(kv => kv.Value.Date);
        if (last.Value.InProgress) return (last.Key, last.Value.Position);
        // à peine commencé (enchaîné automatiquement, puis fermé) : c'est encore celui-là
        if (!last.Value.Watched) return (last.Key, 0);
        // rien de chargé sur la série (lancement : ni épisodes TMDb ni streaming) : l'épisode d'après dans la saison,
        // plutôt que de faire disparaître la série d'« À suivre » ; la vraie réponse remplace la supposition au chargement
        if (!known.Any() && sources.Count == 0)
        {
            var guess = new EpisodeKey(last.Key.Season, last.Key.Episode + 1);
            return watch.TryGetValue(guess, out var g) && g.Watched ? null : (guess, 0);
        }
        if (Next(last.Key, known, sources) is not { } n) return null;
        if (watch.TryGetValue(n.Key, out var p) && p.Watched) return null;
        return (n.Key, 0);
    }
}
