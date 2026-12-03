using Strapontin.Core;

namespace Strapontin.Services;

/// Films et séries des playlists IPTV, vus depuis les fiches TMDb : quand on ouvre une fiche, on cherche le titre dans
/// l'index local (identifiant TMDb donné par Xtream, sinon titre normalisé, titre original et année) et on propose
/// « Regarder en streaming ». Aucun rapprochement en masse, aucune requête par titre.
public static class IPTVVOD
{
    public static IPTVKind Kind(MediaKind k) => k == MediaKind.Tv ? IPTVKind.Series : IPTVKind.Movie;

    /// Versions IPTV d'un titre TMDb, la meilleure qualité d'abord.
    public static List<VODRef> Find(MediaKind kind, int tmdbId, IEnumerable<string> titles, int? year) =>
        Ordered(IPTVStore.Shared.VodLookup.Find(Kind(kind), tmdbId, titles.Where(t => t.Length > 0).ToList(), year)
            .Where(r => r.Episode == null || r.Episode == 1), Media.MakeKey(kind, tmdbId));

    /// Langue puis qualité de Mes préférences (ou du choix fait pour ce titre), la version retenue en tête.
    public static List<VODRef> Ordered(IEnumerable<VODRef> refs, string key)
    {
        var p = MyPrefs.Shared;
        return StreamRank.Order(refs, r => r.Name, r => SourceLabel(r.Name), p.Language(key), p.Quality(key), p.Choice(key)?.StreamVersion);
    }

    /// Ce qui distingue deux versions d'un même titre : qualité et langue (« 4K · MULTI »).
    public static string SourceLabel(string name)
    {
        var up = " " + new string(name.ToUpperInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()) + " ";
        var parts = new List<string>();
        var q = ChannelName.Parse(name).Quality;
        if (q != ChannelQuality.Unknown) parts.Add(q.Label());
        foreach (var tag in new[] { "MULTI", "VOSTFR", "VFF", "VFQ", "VF", "VO", "TRUEFRENCH", "FRENCH" })
        {
            if (!up.Contains($" {tag} ")) continue;
            parts.Add(tag is "TRUEFRENCH" or "FRENCH" ? "VF" : tag);
            break;
        }
        var (country, _) = IPTVCountry.StripPrefix(name);
        if (parts.Count < 2 && country is { } c) parts.Add(IPTVCountry.Flag(c));
        return parts.Count == 0 ? "Standard" : string.Join(" · ", parts);
    }

    /// Lecture en streaming ; la reprise est commune avec la bibliothèque (le plus récent l'emporte).
    public static void Play(string url, string? mediaKey, string title, string? subtitle = null, string progressKey = "",
                            MediaFile? libraryFile = null)
    {
        var store = IPTVStore.Shared;
        var start = 0.0;
        var p = store.Progress.GetValueOrDefault(progressKey);
        if (Watch.TitleFromStreamKey(progressKey) is { } t) start = Watch.Resume(t);   // la position du titre, d'où qu'elle vienne
        else if (p is { Length: >= 2 } && p[0] > 30 && p[0] < p[1] * 0.95) start = p[0];
        if (libraryFile is { InProgress: true, LastPlayed: { } lp } && lp > (p is { Length: > 2 } ? p[2] : 0)) start = libraryFile.Position;
        store.NoteStream(new StreamRecord { Key = progressKey, MediaKey = mediaKey, Title = title, Subtitle = subtitle, Date = Clock.Now });
        PlayerSession.Play([new PlayItem(url, title, subtitle, start) { ProgressKey = progressKey }]);
    }
}

/// Épisodes en streaming d'une série TMDb : la série IPTV trouvée à l'ouverture de la fiche, puis ses épisodes.
public sealed class SeriesStreams : Observable
{
    static readonly Dictionary<int, SeriesStreams> Cache = [];
    public static SeriesStreams Of(int tmdbId)
    {
        if (Cache.TryGetValue(tmdbId, out var s)) return s;
        return Cache[tmdbId] = new SeriesStreams();
    }

    VODRef? @ref;
    List<VODRef> refs = [];
    public VODRef? Ref => @ref;
    /// Toutes les versions de la série chez le fournisseur (FR, VOSTFR, 4K…), la meilleure d'abord.
    public IReadOnlyList<VODRef> Refs => refs;

    public async Task Load(int tmdbId, IEnumerable<string> titles, int? year)
    {
        if (@ref != null) return;
        var all = IPTVVOD.Find(MediaKind.Tv, tmdbId, titles, year);
        if (all.Count == 0) return;
        refs = all;
        @ref = all[0];
        await IPTVStore.Shared.LoadEpisodes(all[0]);
        Raise(nameof(Ref));
    }

    /// Un épisode dans une version précise (ses épisodes sont demandés au besoin).
    public async Task<VODEpisode?> Episode(int season, int episode, VODRef r)
    {
        await IPTVStore.Shared.LoadEpisodes(r);
        return IPTVStore.Shared.Episodes.GetValueOrDefault(r.Id)?.FirstOrDefault(e => e.Season == season && e.Episode == episode);
    }

    public VODEpisode? Episode(int season, int episode) =>
        @ref is { } r ? IPTVStore.Shared.Episodes.GetValueOrDefault(r.Id)?.FirstOrDefault(e => e.Season == season && e.Episode == episode) : null;
}
