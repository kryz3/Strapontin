using System.Text;
using System.Text.RegularExpressions;

namespace Strapontin.Core;

// Téléchargements présentés comme le reste de la bibliothèque : une affiche par fiche, avec la progression.
// Ici la logique pure (testée) : état d'un torrent, lien torrent ↔ fiche, regroupement en cartes.

/// État simplifié d'un téléchargement, pour l'affiche et la fiche.
public enum DownloadPhase { Downloading, Waiting, Metadata, Checking, Queued, Paused, Error, Done }

public static class DownloadPhaseExt
{
    /// Libellé court (pastille sur l'affiche).
    public static string Label(this DownloadPhase p) => p switch
    {
        DownloadPhase.Downloading => "Téléchargement",
        DownloadPhase.Waiting => "En attente de sources",
        DownloadPhase.Metadata => "Préparation",
        DownloadPhase.Checking => "Vérification",
        DownloadPhase.Queued => "En file d'attente",
        DownloadPhase.Paused => "En pause",
        DownloadPhase.Error => "Erreur",
        _ => "Terminé",
    };

    /// Pour une carte qui regroupe plusieurs torrents : l'état le plus parlant l'emporte.
    internal static int Priority(this DownloadPhase p) => p switch
    {
        DownloadPhase.Error => 0, DownloadPhase.Downloading => 1, DownloadPhase.Checking => 2, DownloadPhase.Metadata => 3,
        DownloadPhase.Waiting => 4, DownloadPhase.Queued => 5, DownloadPhase.Paused => 6, _ => 7,
    };

    public static DownloadPhase Phase(this Torrent t)
    {
        if (t.IsDone) return DownloadPhase.Done;
        return t.State switch
        {
            "downloading" or "forcedDL" => DownloadPhase.Downloading,
            "stalledDL" => DownloadPhase.Waiting,
            "metaDL" => DownloadPhase.Metadata,
            "checkingDL" or "checkingUP" or "checkingResumeData" or "moving" => DownloadPhase.Checking,
            "queuedDL" => DownloadPhase.Queued,
            "pausedDL" or "stoppedDL" => DownloadPhase.Paused,
            "error" or "missingFiles" => DownloadPhase.Error,
            _ => t.Progress >= 1 ? DownloadPhase.Done : DownloadPhase.Downloading,
        };
    }
}

/// D'où vient un téléchargement.
public enum DownloadSource { Tracker, Manual }

/// Lien persistant entre un torrent (son empreinte) et une fiche TMDb.
/// Tous les champs sauf l'empreinte sont optionnels : un fichier écrit par une autre version se relit toujours.
public sealed class DownloadLink
{
    public string Hash { get; set; } = "";
    /// Clé de fiche (« movie:123 », « tv:456 ») ; null = pas (encore) identifié.
    public string? MediaKey { get; set; }
    /// Copie de la fiche (titre, affiche…) : la carte s'affiche même si le film n'est pas encore dans la bibliothèque.
    public Media? Media { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    /// Dernier épisode si le torrent en contient plusieurs.
    public int? EpisodeEnd { get; set; }
    public DownloadSource? Source { get; set; }
    /// Nom pour lequel l'identification automatique a déjà été tentée (on ne réessaie pas toutes les 2 s).
    public string? TriedName { get; set; }
    /// Rattaché à la main : l'identification automatique ne le touche plus.
    public bool? Manual { get; set; }
    public double? Added { get; set; }

    public DownloadLink() { }

    public DownloadLink(string hash, string? mediaKey = null, Media? media = null, int? season = null, int? episode = null,
                        DownloadSource? source = null, double? added = -1)
    {
        Hash = hash.ToLowerInvariant();
        MediaKey = mediaKey ?? media?.Key;
        Media = media;
        Season = season;
        Episode = episode;
        Source = source;
        Added = added == -1 ? Clock.Now : added;
    }

    public DownloadLink Clone() => (DownloadLink)MemberwiseClone();
}

/// Carnet des liens, enregistré dans downloads.json.
public sealed class DownloadLinkBook
{
    public Dictionary<string, DownloadLink> Links { get; set; } = [];

    public DownloadLink? this[string hash] => Links.GetValueOrDefault(hash.ToLowerInvariant());

    /// Envoi depuis une fiche (ou suivi) : la fiche est connue, elle remplace une identification automatique.
    public void Record(string hash, Media? media, string? mediaKey, int? season, int? episode, int? episodeEnd = null,
                       DownloadSource source = DownloadSource.Tracker)
    {
        var h = hash.ToLowerInvariant();
        var l = Links.GetValueOrDefault(h) ?? new DownloadLink(h);
        if ((mediaKey ?? media?.Key) is { Length: > 0 } key)
        {
            l.MediaKey = key;
            if (media != null) l.Media = media; else if (l.Media?.Key != key) l.Media = null;
        }
        l.Season = season ?? l.Season;
        l.Episode = episode ?? l.Episode;
        l.EpisodeEnd = episodeEnd ?? l.EpisodeEnd;
        l.Source = source;
        Links[h] = l;
    }

    /// Ajout à la main (glisser-déposer, magnet) : on note l'empreinte, l'identification viendra ensuite.
    public void RecordManual(string hash)
    {
        var h = hash.ToLowerInvariant();
        if (Links.ContainsKey(h)) return;
        Links[h] = new DownloadLink(h, source: DownloadSource.Manual);
    }

    /// Rattachement choisi par l'utilisateur.
    public void Assign(string hash, Media media, int? season = null, int? episode = null)
    {
        var h = hash.ToLowerInvariant();
        var l = Links.GetValueOrDefault(h) ?? new DownloadLink(h, source: DownloadSource.Manual);
        if (media.Kind == MediaKind.Movie) { l.Season = null; l.Episode = null; l.EpisodeEnd = null; }
        else if (season != null) { l.Season = season; l.Episode = episode; l.EpisodeEnd = null; }
        l.MediaKey = media.Key;
        l.Media = media;
        l.Manual = true;
        Links[h] = l;
    }

    /// Résultat de l'identification automatique d'un nom de torrent (null = rien trouvé, on ne réessaie pas ce nom).
    public void Identified(string hash, string name, Media? media, int? season, int? episode)
    {
        var h = hash.ToLowerInvariant();
        var l = Links.GetValueOrDefault(h) ?? new DownloadLink(h, source: DownloadSource.Manual);
        l.TriedName = name;
        if (l.Manual != true && l.MediaKey == null && media != null)
        {
            l.MediaKey = media.Key;
            l.Media = media;
            l.Season ??= season;
            l.Episode ??= episode;
        }
        Links[h] = l;
    }

    /// Torrents envoyés avant l'existence du carnet : l'historique de l'indexeur donne déjà empreinte ↔ fiche.
    public void Seed(IEnumerable<GrabRecord> history)
    {
        foreach (var r in history)
        {
            if (r.InfoHash?.ToLowerInvariant() is not { Length: > 0 } h || r.FollowId.Length == 0 || this[h]?.MediaKey != null) continue;
            var l = Links.GetValueOrDefault(h) ?? new DownloadLink(h, source: DownloadSource.Tracker, added: r.Date);
            l.MediaKey = r.FollowId;
            l.Season = r.Season;
            l.Episode = r.Episode;
            Links[h] = l;
        }
    }

    /// Faut-il tenter d'identifier ce torrent ? (pas de fiche, nom réel connu, pas déjà essayé avec ce nom)
    public bool NeedsIdentification(Torrent t)
    {
        var l = this[t.Hash];
        if (l?.MediaKey != null || l?.Manual == true) return false;
        if (TorrentGuess.Parse(t.Name) == null) return false;
        return l?.TriedName != t.Name;
    }

    /// Fiches connues par leur clé mais sans copie (liens issus de l'historique) : à compléter par TMDb.
    public List<string> KeysWithoutMedia =>
        Links.Values.Where(l => l.Media == null).Select(l => l.MediaKey).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToList();

    public void Fill(Media media)
    {
        foreach (var l in Links.Values.Where(l => l.MediaKey == media.Key && l.Media == null)) l.Media = media;
    }

    /// Oublie les liens des torrents retirés du moteur depuis plus d'une semaine (le carnet ne grossit pas sans fin).
    public void Prune(ISet<string> present, double? now = null)
    {
        var n = now ?? Clock.Now;
        Links = Links.Where(kv => present.Contains(kv.Key) || n - (kv.Value.Added ?? n) < 7 * 86400)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }
}

/// Ce qu'on devine d'un nom de torrent pour chercher sa fiche.
public sealed record TorrentGuess(MediaKind Kind, string Title, int? Year, int? Season, int? Episode, int? EpisodeEnd = null)
{
    /// null si le nom n'apprend rien (vide, ou juste l'empreinte tant que le magnet n'a pas ses métadonnées).
    public static TorrentGuess? Parse(string rawName)
    {
        var name = rawName.Trim();
        if (name.Length == 0) return null;
        if (Regex.IsMatch(name, "^[0-9a-fA-F]{40}$|^[A-Za-z2-7]{32}$")) return null;
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        if (FilenameParser.VideoExtensions.Contains(ext) || ext == "torrent") name = name[..^(ext.Length + 1)];
        var info = ReleaseInfo.Parse(name);
        var title = info.Title.Trim();
        if (title.Length < 2) return null;
        return new TorrentGuess(info.Season != null ? MediaKind.Tv : MediaKind.Movie, title, info.Year, info.Season, info.Episode, info.EpisodeEnd);
    }
}

public static class TorrentPayloadNames
{
    /// Nom lisible avant même que le moteur l'ait : « dn » du magnet, ou « name » du .torrent.
    public static string? DisplayName(this TorrentPayload p)
    {
        switch (p)
        {
            case TorrentPayload.MagnetLink m:
            {
                var q = m.Uri.IndexOf('?');
                if (q < 0) return null;
                foreach (var part in m.Uri[(q + 1)..].Split('&'))
                {
                    var eq = part.IndexOf('=');
                    if (eq <= 0 || part[..eq] != "dn") continue;
                    var dn = Uri.UnescapeDataString(part[(eq + 1)..].Replace("+", " "));   // magnets : « + » pour les espaces
                    return dn.Length == 0 ? null : dn;
                }
                return null;
            }
            case TorrentPayload.File f:
                return InfoName(f.Data) ?? Path.GetFileNameWithoutExtension(f.Name);
        }
        return null;
    }

    internal static string? InfoName(byte[] b)
    {
        if (b.Length == 0 || b[0] != (byte)'d') return null;
        var i = 1;
        while (i < b.Length && b[i] != (byte)'e')
        {
            if (Bencode.String(b, ref i) is not { } key) return null;
            if (key.AsSpan().SequenceEqual("info"u8) && i < b.Length && b[i] == (byte)'d')
            {
                i++;
                while (i < b.Length && b[i] != (byte)'e')
                {
                    if (Bencode.String(b, ref i) is not { } k) return null;
                    if (k.AsSpan().SequenceEqual("name"u8))
                        return Bencode.String(b, ref i) is { } v ? Encoding.UTF8.GetString(v) : null;
                    if (!Bencode.Skip(b, ref i)) return null;
                }
                return null;
            }
            if (!Bencode.Skip(b, ref i)) return null;
        }
        return null;
    }
}

/// Une carte « en téléchargement » : une fiche (tous ses torrents), ou un torrent qu'on n'a pas su rattacher.
public sealed record DownloadEntry
{
    /// Clé de fiche, ou « dl:<empreinte> » pour un torrent non identifié.
    public string Id { get; init; } = "";
    public string? MediaKey { get; init; }
    public Media? Media { get; init; }
    public MediaKind Kind { get; init; }
    public string Title { get; init; } = "";
    public int? Year { get; init; }
    /// Tous les torrents de la fiche, les actifs d'abord.
    public List<Torrent> Torrents { get; init; } = [];
    /// Torrents pris en compte pour la progression : ceux encore en cours, sinon tous.
    public List<Torrent> Current { get; init; } = [];
    public List<int> Seasons { get; init; } = [];
    public int? Episode { get; init; }
    public double Progress { get; init; }
    public DownloadPhase Phase { get; init; }
    public long Dlspeed { get; init; }
    public long Eta { get; init; }
    public double AddedOn { get; init; }

    public bool IsDone => Phase == DownloadPhase.Done;
    public List<string> Hashes => Torrents.Select(t => t.Hash).ToList();
    public List<string> CurrentHashes => Current.Select(t => t.Hash).ToList();
    public bool IsIdentified => MediaKey != null;

    /// « Saison 2 », « Saisons 1 et 2 », « S02E05 » ; vide pour un film.
    public string SeasonLabel
    {
        get
        {
            if (Kind != MediaKind.Tv || Seasons.Count == 0) return "";
            if (Seasons.Count == 1 && Episode is { } e) return $"S{Seasons[0]:00}E{e:00}";
            if (Seasons.Count == 1) return $"Saison {Seasons[0]}";
            return "Saisons " + string.Join(", ", Seasons.Take(Seasons.Count - 1)) + $" et {Seasons[^1]}";
        }
    }
}

public static class DownloadBoard
{
    /// Regroupe les torrents du moteur en cartes : une par fiche, en cours d'abord (du plus récent au plus ancien).
    public static List<DownloadEntry> Build(IEnumerable<Torrent> torrents, DownloadLinkBook book)
    {
        var groups = new Dictionary<string, List<Torrent>>();
        var order = new List<string>();
        foreach (var t in torrents)
        {
            var key = book[t.Hash]?.MediaKey ?? $"dl:{t.Hash.ToLowerInvariant()}";
            if (!groups.TryGetValue(key, out var l)) { order.Add(key); groups[key] = l = []; }
            l.Add(t);
        }
        var entries = order.Select(key =>
        {
            var ts = groups[key].OrderBy(t => t.IsDone ? 1 : 0).ThenBy(t => -t.AddedOn).ToList();
            var active = ts.Where(t => !t.IsDone).ToList();
            var current = active.Count == 0 ? ts : active;
            var link = ts.Select(t => book[t.Hash]).FirstOrDefault(l => l?.Media != null) ?? book[ts[0].Hash];
            var guess = TorrentGuess.Parse(ts[0].Name);
            var mediaKey = key.StartsWith("dl:") ? null : key;
            var kind = link?.Media?.Kind ?? (mediaKey != null ? KindOf(mediaKey) : null) ?? guess?.Kind ?? MediaKind.Movie;
            var seasons = current.Select(t => book[t.Hash]?.Season ?? TorrentGuess.Parse(t.Name)?.Season).OfType<int>().Distinct().Order().ToList();
            var episodes = current.Select(t => book[t.Hash]?.Episode ?? TorrentGuess.Parse(t.Name)?.Episode).OfType<int>().ToList();
            var total = current.Sum(t => Math.Max(0, t.Size));
            var progress = total > 0
                ? current.Sum(t => t.Progress * Math.Max(0, t.Size)) / total
                : current.Sum(t => t.Progress) / Math.Max(1, current.Count);
            var phase = current.Select(t => t.Phase()).OrderBy(p => p.Priority()).Cast<DownloadPhase?>().FirstOrDefault() ?? DownloadPhase.Done;
            int? episode = null;
            if (current.Count == 1 && episodes.Count == 1 && EpisodeTransfer.Make(current[0], book[current[0].Hash]) is { Episodes: { } r } && r.Lo == r.Hi)
                episode = episodes[0];
            return new DownloadEntry
            {
                Id = key, MediaKey = mediaKey, Media = link?.Media, Kind = kind,
                Title = link?.Media?.Title ?? guess?.Title ?? ts[0].Name,
                Year = link?.Media?.Year ?? guess?.Year,
                Torrents = ts, Current = current, Seasons = seasons, Episode = episode,
                Progress = Math.Min(1, Math.Max(0, progress)), Phase = phase,
                Dlspeed = current.Sum(t => t.Dlspeed), Eta = current.Select(t => t.Eta).DefaultIfEmpty(0).Max(),
                AddedOn = ts.Select(t => t.AddedOn).DefaultIfEmpty(0).Max(),
            };
        }).ToList();
        return entries.OrderBy(e => e.IsDone ? 1 : 0).ThenBy(e => -e.AddedOn).ToList();
    }

    internal static MediaKind? KindOf(string key) => MediaKindExt.Parse(key.Split(':')[0]);
}

public static class FollowExt
{
    /// Fiche minimale tirée d'un suivi (titre, année, affiche) pour la carte de téléchargement.
    public static Media AsMedia(this Follow f) => new(f.TmdbId, f.Kind, f.Title)
    {
        OriginalTitle = f.OriginalTitle, Year = f.Year, PosterPath = f.PosterPath, ImdbId = f.ImdbId, TvdbId = f.TvdbId,
    };
}

/// Résultats de l'indexeur pour une recherche, comptés par fiche (pastille « 12 versions » sur les affiches de la recherche).
public static class TrackerAvailability
{
    public static int Count(IEnumerable<TorznabItem> items, MediaKind kind, int tmdbId, string title, string? originalTitle = null, int? year = null)
    {
        var f = new Follow(new Media(tmdbId, kind, title) { OriginalTitle = originalTitle, Year = year });
        return items.Count(i => AutoGrab.Matches(i, f));
    }
}
