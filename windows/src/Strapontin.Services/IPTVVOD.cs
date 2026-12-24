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
        // le pays en tête (« FR| », « IT| », drapeau) ; « EN| » n'est pas un pays mais l'anglais : sans quoi deux
        // versions ne se distinguent pas et le choix d'une version ne peut pas être retenu
        if (parts.Count < 2 && IPTVCountry.PrefixCountry(name) is { } c) parts.Add(c == "EN" ? "EN" : IPTVCountry.Flag(c));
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

    bool retrying;

    public async Task Load(int tmdbId, IEnumerable<string> titles, int? year)
    {
        await UiThread.Switch();
        if (refs.Count == 0)
        {
            var all = IPTVVOD.Find(MediaKind.Tv, tmdbId, titles, year);
            if (all.Count == 0) return;
            refs = all;
            @ref = all[0];
            Raise(nameof(Ref));
        }
        // la version préférée d'abord, puis les autres langues : un épisode absent de l'une (ou une version
        // dont le serveur ne répond pas) se trouve dans une autre
        var store = IPTVStore.Shared;
        foreach (var r in refs.ToList()) { await store.LoadEpisodes(r); await UiThread.Switch(); Raise(nameof(Ref)); }
        VODRef? Found() => refs.FirstOrDefault(r => (store.Episodes.GetValueOrDefault(r.Id)?.Count ?? 0) > 0);
        if (Found() == null && !retrying)
        {
            // aucune version n'a répondu : un nouvel essai un peu plus tard
            retrying = true;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                foreach (var r in refs.ToList()) { await store.LoadEpisodes(r); await UiThread.Switch(); Raise(nameof(Ref)); }
            }
            finally { retrying = false; }
        }
        if (Found() is { } first && first.Id != @ref?.Id) { @ref = first; Raise(nameof(Ref)); }
    }

    /// Un épisode dans une version précise (ses épisodes sont demandés au besoin).
    public async Task<VODEpisode?> Episode(int season, int episode, VODRef r)
    {
        await IPTVStore.Shared.LoadEpisodes(r);
        return IPTVStore.Shared.Episodes.GetValueOrDefault(r.Id)?.FirstOrDefault(e => e.Season == season && e.Episode == episode);
    }

    /// L'épisode dans la version retenue, sinon dans n'importe quelle autre version de la série.
    public VODEpisode? Episode(int season, int episode)
    {
        var store = IPTVStore.Shared;
        foreach (var r in (@ref is { } x ? new[] { x } : []).Concat(refs))
            if (store.Episodes.GetValueOrDefault(r.Id)?.FirstOrDefault(e => e.Season == season && e.Episode == episode) is { } found) return found;
        return null;
    }
}
