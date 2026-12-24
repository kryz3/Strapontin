using Strapontin.Core;

namespace Strapontin.Services;

/// Le suivi d'un titre (film ou épisode TMDb), quelle que soit la source : fichier de la bibliothèque, streaming IPTV.
///
/// Un seul état par titre : la position la plus récente, d'où qu'elle vienne, sert à reprendre ; « vu » vaut pour
/// toutes les sources. Le streaming garde ses points dans IPTVStore (clé « stream:<titre> ») ; les fichiers dans la
/// bibliothèque ; chaque lecture met les deux à jour.
public static class Watch
{
    // MARK: clés

    public static TitleKey? Key(MediaFile f)
    {
        if (TMDbLink.ParseKey(f.MediaKey) is not { } p) return null;
        if (p.Kind == MediaKind.Tv)
            return f.Season is { } s && f.Episode is { } e ? new TitleKey(MediaKind.Tv, p.Id, new EpisodeKey(s, e)) : null;
        return new TitleKey(MediaKind.Movie, p.Id);
    }

    public static string StreamKey(TitleKey k) => "stream:" + k.Id;

    public static TitleKey? TitleFromStreamKey(string key) =>
        key.StartsWith("stream:", StringComparison.Ordinal) ? TitleKey.FromId(key[7..]) : null;

    // MARK: points

    public static WatchPoint? FilePoint(MediaFile f) =>
        f.Watched || (f.LastPlayed ?? 0) > 0 ? new WatchPoint(f.Position, f.Duration, f.LastPlayed ?? 0, f.Watched) : null;

    public static WatchPoint? StreamPoint(TitleKey k)
    {
        if (!IPTVStore.Shared.Progress.TryGetValue(StreamKey(k), out var p) || p.Length < 2) return null;
        var watched = p[1] > 0 && p[0] >= p[1] * 0.95;
        return new WatchPoint(watched ? 0 : p[0], p[1], p.Length > 2 ? p[2] : 0, watched);
    }

    /// Fichiers de la bibliothèque pour ce titre.
    public static List<MediaFile> Files(TitleKey k) => LibraryStore.Shared.Files.Where(f =>
        f.MediaKey == k.MediaKey && (k.Episode is not { } e || (f.Season == e.Season && f.Episode == e.Episode))).ToList();

    public static WatchPoint? Point(TitleKey k) =>
        Files(k).Select(FilePoint).Aggregate(StreamPoint(k), (a, b) => WatchMerge.Latest(a, b));

    public static double Resume(TitleKey k) => Point(k) is { InProgress: true } p ? p.Position : 0;

    // MARK: écrire

    /// Après une lecture (fichier ou streaming) : le titre est à jour pour toutes ses sources.
    /// `playedPath` : le fichier qui vient d'être lu (déjà enregistré par la bibliothèque).
    public static void Save(TitleKey k, double position, double duration, bool finished, string? playedPath = null)
    {
        var watched = finished || (duration > 0 && position >= duration * 0.95);
        IPTVStore.Shared.SaveProgress(StreamKey(k), watched ? Math.Max(duration, 1) : position, Math.Max(duration, watched ? 1 : 0));
        foreach (var f in Files(k).Where(f => f.Path != playedPath))
            LibraryStore.Shared.SaveProgress(f.Path, position, duration > 0 ? duration : f.Duration, watched);
    }

    public static void SetWatched(TitleKey k, bool watched)
    {
        if (watched) IPTVStore.Shared.SaveProgress(StreamKey(k), 1, 1);
        else IPTVStore.Shared.ClearProgress(StreamKey(k));
        var paths = Files(k).Select(f => f.Path).ToList();
        if (paths.Count > 0) LibraryStore.Shared.SetWatched(paths, watched, mirror: false);
    }

    // MARK: lire avec la meilleure source

    /// Fichier si on l'a, sinon streaming ; false : il faut le télécharger (la fiche le propose).
    /// Une saison entière (épisodes déjà sortis) vue ou pas vue : « vu » se marque par épisode ou par saison, jamais
    /// pour toute une série.
    public static void SetSeasonWatched(int tmdbId, int season, IEnumerable<int> episodes, bool watched)
    {
        foreach (var e in episodes) SetWatched(new TitleKey(MediaKind.Tv, tmdbId, new EpisodeKey(season, e)), watched);
    }

    /// Les épisodes vus d'une série, toutes sources : une seule lecture pour toute la fiche (onglets de saison, compteurs).
    public static HashSet<EpisodeKey> WatchedEpisodes(int tmdbId)
    {
        var mk = new TitleKey(MediaKind.Tv, tmdbId).MediaKey;
        var output = new HashSet<EpisodeKey>();
        foreach (var f in LibraryStore.Shared.Files)
            if (f.MediaKey == mk && f.Watched && f.Season is { } s && f.Episode is { } e) output.Add(new EpisodeKey(s, e));
        var prefix = "stream:" + mk + ":";
        foreach (var (k, p) in IPTVStore.Shared.Progress)
            if (k.StartsWith(prefix, StringComparison.Ordinal) && p.Length >= 2 && p[1] > 0 && p[0] >= p[1] * 0.95
                && TitleFromStreamKey(k)?.Episode is { } ep) output.Add(ep);
        return output;
    }

    public static async Task<bool> PlayBest(TitleKey k, string title, int? year)
    {
        if (Files(k).FirstOrDefault() is { } f && LibraryStore.Shared.Items.FirstOrDefault(i => i.Files.Any(x => x.Path == f.Path)) is { } item)
        {
            Playback.Play(item, item.Files.First(x => x.Path == f.Path), resume: true);
            return true;
        }
        switch (k.Kind)
        {
            case MediaKind.Movie:
                if (IPTVVOD.Find(MediaKind.Movie, k.TmdbId, [title], year).FirstOrDefault() is { } r && IPTVStore.Shared.Url(r) is { } u)
                {
                    IPTVVOD.Play(u, k.MediaKey, title, progressKey: StreamKey(k));
                    return true;
                }
                break;
            case MediaKind.Tv:
                if (k.Episode is not { } e) return false;
                var streams = SeriesStreams.Of(k.TmdbId);
                await streams.Load(k.TmdbId, [title], year);
                if (streams.Episode(e.Season, e.Episode) is { } v)
                {
                    IPTVVOD.Play(v.Url, k.MediaKey, title, PlayItem.Stream(v.Url, title, k).Subtitle, StreamKey(k));
                    return true;
                }
                break;
        }
        return false;
    }
}

/// « À suivre » : un titre par fiche (film commencé, prochain épisode d'une série), toutes sources confondues.
public sealed record ContinueEntry(TitleKey Key, string Title, int? Year, double Fraction, double Date, string? Backdrop)
{
    public string Id => Key.MediaKey;
    public string? Label => Key.Episode is { } e ? $"S{e.Season} · É{e.Episode}" : null;
}

public static class ContinueWatching
{
    const string HiddenKey = "continueHidden";

    /// Retiré d'« À suivre » (jusqu'à la prochaine lecture de ce titre).
    public static void Hide(string mediaKey)
    {
        var h = Defaults.Get<Dictionary<string, double>>(HiddenKey) ?? [];
        h[mediaKey] = Clock.Now;
        Defaults.Set(HiddenKey, h);
        Changed?.Invoke();
    }

    public static event Action? Changed;

    /// Séries dont on a déjà lancé le chargement (épisodes TMDb, streaming) pour « À suivre » : une fois par lancement.
    static readonly HashSet<int> Warmed = [];

    /// Au lancement, rien n'est chargé sur une série qu'on n'a pas rouverte : sans ses épisodes, impossible de savoir
    /// lequel suit. On les charge en arrière-plan, une fois, puis la rangée se recalcule.
    static void Warm(int id, int season, string title, int? year)
    {
        if (!Warmed.Add(id)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await SeriesModel.Of(id).LoadAround(season);
                await SeriesStreams.Of(id).Load(id, [title], year);
            }
            catch (Exception) { }
            UiThread.Post(() => Changed?.Invoke());
        });
    }

    public static List<ContinueEntry> Entries(MediaKind? kind)
    {
        var lib = LibraryStore.Shared;
        var iptv = IPTVStore.Shared;
        var hidden = Defaults.Get<Dictionary<string, double>>(HiddenKey) ?? [];
        // les fiches touchées, par la bibliothèque ou le streaming
        var titles = new Dictionary<string, (string Title, int? Year, string? Backdrop)>();
        foreach (var i in lib.Items) if (i.Media is { } m) titles[m.Key] = (m.Title, m.Year, m.BackdropPath);
        // regardé en streaming : la fiche TMDb (titre, année, image), demandée au besoin
        foreach (var r in iptv.Streams)
        {
            if (r.MediaKey is not { } k || titles.ContainsKey(k)) continue;
            if (TitleArt.Shared.Media(k) is { } m) titles[k] = (m.Title, m.Year, m.BackdropPath);
            else { TitleArt.Shared.Request(k); titles[k] = (r.Title, null, null); }
        }
        var outp = new List<ContinueEntry>();
        foreach (var (mk, info) in titles)
        {
            if (TMDbLink.ParseKey(mk) is not { } p || (kind != null && kind != p.Kind)) continue;
            if (p.Kind == MediaKind.Movie)
            {
                var t = new TitleKey(MediaKind.Movie, p.Id);
                if (Watch.Point(t) is not { InProgress: true } wp || wp.Date <= hidden.GetValueOrDefault(mk)) continue;
                outp.Add(new ContinueEntry(t, info.Title, info.Year, wp.Fraction, wp.Date, info.Backdrop));
            }
            else
            {
                var watch = new Dictionary<EpisodeKey, WatchPoint>();
                var files = new Dictionary<EpisodeKey, string>();
                foreach (var f in lib.Files.Where(f => f.MediaKey == mk))
                {
                    if (f.Season is not { } s || f.Episode is not { } e) continue;
                    files[new EpisodeKey(s, e)] = f.Path;
                    if (Watch.FilePoint(f) is { } fp) watch[new EpisodeKey(s, e)] = fp;
                }
                var prefix = $"stream:{mk}:";
                foreach (var key in iptv.Progress.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    if (Watch.TitleFromStreamKey(key) is not { Episode: { } e } t || Watch.StreamPoint(t) is not { } sp) continue;
                    watch[e] = WatchMerge.Latest(watch.GetValueOrDefault(e), sp)!;
                }
                if (watch.Count == 0) continue;
                var lastSeen = watch.MaxBy(kv => kv.Value.Date);
                var last = lastSeen.Value.Date;
                if (last <= hidden.GetValueOrDefault(mk)) continue;
                var series = SeriesModel.Of(p.Id);
                var known = series.Episodes.SelectMany(kv => kv.Value.Keys.Select(e => new EpisodeKey(kv.Key, e))).ToList();
                var streams = SeriesStreams.Of(p.Id);
                var streamURLs = new Dictionary<EpisodeKey, string>();
                if (streams.Ref is { } r)
                    foreach (var e in iptv.Episodes.GetValueOrDefault(r.Id) ?? []) streamURLs[new EpisodeKey(e.Season, e.Episode)] = e.Url;
                if (!series.Episodes.ContainsKey(lastSeen.Key.Season) || streams.Ref == null)
                    Warm(p.Id, lastSeen.Key.Season, info.Title, info.Year);
                if (CrossSource.UpNext(watch, known, CrossSource.Sources(files, streamURLs)) is not { } up) continue;
                var pt = watch.GetValueOrDefault(up.Key);
                outp.Add(new ContinueEntry(new TitleKey(MediaKind.Tv, p.Id, up.Key), info.Title, info.Year,
                                           pt?.InProgress == true ? pt.Fraction : 0, last, info.Backdrop));
            }
        }
        return outp.OrderByDescending(e => e.Date).ToList();
    }
}

/// Fiches TMDb des titres qu'on affiche sans les avoir dans la bibliothèque (regardés en streaming) : titre, année,
/// images. Tout ce qui s'affiche vient d'ici ou de la bibliothèque, jamais du fournisseur IPTV.
public sealed class TitleArt : Observable
{
    public static TitleArt Shared { get; } = new();
    readonly Dictionary<string, Media> media = [];
    readonly HashSet<string> asked = [];

    public Media? Media(string mediaKey) => LibraryStore.Shared.Media.GetValueOrDefault(mediaKey) ?? media.GetValueOrDefault(mediaKey);

    /// Demande la fiche une fois (TMDb, avec son cache disque).
    public void Request(string mediaKey)
    {
        if (Media(mediaKey) != null || !asked.Add(mediaKey) || TMDbLink.ParseKey(mediaKey) is not { } p) return;
        var s = AppSettings.Shared;
        if (s.EffectiveTMDbKey.Length == 0) return;
        var c = new TMDbClient(s.EffectiveTMDbKey, s.TMDbLanguage, s.OmdbKey);
        _ = Task.Run(async () =>
        {
            try
            {
                var m = await c.Details(p.Kind, p.Id);
                UiThread.Post(() => { media[mediaKey] = m; Raise(nameof(Media)); });
            }
            catch (Exception) { }
        });
    }
}
