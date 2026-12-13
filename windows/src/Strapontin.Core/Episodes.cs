namespace Strapontin.Core;

// Séries épisode par épisode : quel torrent couvre quel épisode, état d'une ligne, quoi proposer pour la saison.
// Logique pure (testée), sans réseau ni interface.

/// Ce qu'un torrent du moteur apporte à une série : un épisode, un groupe d'épisodes ou une saison entière.
public sealed record EpisodeTransfer(Torrent Torrent, int Season, IntRange? Episodes)
{
    public bool IsPack => Episodes == null;

    public bool Covers(int season, int episode) => Season == season && (Episodes?.Contains(episode) ?? true);

    /// Le lien gardé dans downloads.json fait foi ; le nom du torrent complète ce qui manque.
    public static EpisodeTransfer? Make(Torrent torrent, DownloadLink? link)
    {
        var guess = TorrentGuess.Parse(torrent.Name);
        if ((link?.Season ?? guess?.Season) is not { } season) return null;
        IntRange? eps = null;
        if (link?.Episode is { } first) eps = new IntRange(first, Math.Max(first, link.EpisodeEnd ?? first));
        else if (guess?.Episode is { } g) eps = new IntRange(g, Math.Max(g, guess.EpisodeEnd ?? g));
        return new EpisodeTransfer(torrent, season, eps);
    }

    /// Pour le suivi automatique : ce que ces téléchargements occupent déjà (épisode 0 = saison complète).
    public static HashSet<EpisodeKey> Occupied(IEnumerable<EpisodeTransfer> transfers) =>
        transfers.SelectMany(t => t.Episodes is { } r ? r.Values.Select(e => new EpisodeKey(t.Season, e)) : [new EpisodeKey(t.Season, 0)])
            .ToHashSet();
}

/// État d'une ligne d'épisode, du plus fort au plus faible.
public abstract record EpisodeStatus
{
    public sealed record Owned : EpisodeStatus;
    public sealed record Sending : EpisodeStatus;
    public sealed record Downloading(string Hash, double Progress, DownloadPhase Phase, bool InPack) : EpisodeStatus;
    /// Téléchargé, pas encore vu par le scan.
    public sealed record Arriving : EpisodeStatus;
    /// Nombre de versions de cet épisode seul.
    public sealed record Available(int Count) : EpisodeStatus;
    /// Pas de version à part, mais une saison complète le contient.
    public sealed record InSeasonPack : EpisodeStatus;
    public sealed record Upcoming : EpisodeStatus;
    /// Diffusé, rien sur l'indexeur.
    public sealed record Unavailable : EpisodeStatus;
    /// Indexeur pas (encore) consulté.
    public sealed record Unknown : EpisodeStatus;

    public bool IsBusy => this is Sending or Downloading or Arriving;
}

public static class EpisodeRules
{
    /// - versions : releases de cet épisode seul ; null = indexeur pas consulté.
    /// - airDate, today : « aaaa-mm-jj ».
    public static EpisodeStatus Status(int season, int episode, ISet<EpisodeKey> owned, IEnumerable<EpisodeTransfer> transfers,
                                       bool sending, int? versions, bool hasPack, string? airDate, string today)
    {
        if (owned.Contains(new EpisodeKey(season, episode))) return new EpisodeStatus.Owned();
        var mine = transfers.Where(t => t.Covers(season, episode)).ToList();
        if (mine.Any(t => t.Torrent.IsDone)) return new EpisodeStatus.Arriving();
        // le plus avancé ; un torrent en erreur ne s'affiche que s'il n'y a que lui
        if (mine.MaxBy(Rank) is { } t)
            return new EpisodeStatus.Downloading(t.Torrent.Hash, t.Torrent.Progress, t.Torrent.Phase(), t.IsPack);
        if (sending) return new EpisodeStatus.Sending();
        // une version publiée passe avant la date (avant-premières, décalage horaire)
        if (versions is > 0) return new EpisodeStatus.Available(versions.Value);
        if (!string.IsNullOrEmpty(airDate) && string.CompareOrdinal(airDate, today) > 0) return new EpisodeStatus.Upcoming();
        if (versions == null) return new EpisodeStatus.Unknown();
        return hasPack ? new EpisodeStatus.InSeasonPack() : new EpisodeStatus.Unavailable();
    }

    static double Rank(EpisodeTransfer t) => t.Torrent.Phase() == DownloadPhase.Error ? -1 : t.Torrent.Progress;

    /// Épisodes présents d'après les fichiers (un fichier « S01E01E02 » en apporte deux).
    public static HashSet<EpisodeKey> Owned(IEnumerable<MediaFile> files)
    {
        var outp = new HashSet<EpisodeKey>();
        foreach (var f in files)
        {
            if (f.Season is not { } s || f.Episode is not { } e) continue;
            outp.Add(new EpisodeKey(s, e));
            var info = ReleaseInfo.Parse(Path.GetFileNameWithoutExtension(f.FileName));
            if (info.Season == s && info.Episode == e && info.Episodes is { } r)
                foreach (var x in r.Values) outp.Add(new EpisodeKey(s, x));
        }
        return outp;
    }

    /// Homonymes sans identifiant (« One.Piece.2023.S02 » pour la série de 1999) : l'année du nom doit être celle de la
    /// série ou celle où la saison a été diffusée. Rien à comparer → on garde.
    public static bool YearFits(int? year, int? seriesYear, IEnumerable<string> airDates)
    {
        if (year is not { } y || seriesYear is not { } sy || Math.Abs(y - sy) <= 1) return true;
        var aired = airDates.Select(d => d.Length >= 4 && int.TryParse(d[..4], out var v) ? (int?)v : null).OfType<int>().ToList();
        if (aired.Count == 0) return true;
        return y >= aired.Min() - 1 && y <= aired.Max() + 1;
    }

    /// Fichiers d'un téléchargement fini → leur épisode. Un torrent d'un seul épisode et d'un seul fichier prend
    /// l'épisode du lien (le nom du fichier peut ne rien dire) ; sinon chaque fichier garde son numéro.
    public static Dictionary<string, EpisodeKey> Placement(IReadOnlyList<MediaFile> files, int? season, int? episode)
    {
        var outp = new Dictionary<string, EpisodeKey>();
        foreach (var f in files)
        {
            if (season is { } s && episode is { } e && files.Count == 1) outp[f.Path] = new EpisodeKey(s, e);
            else if (f.Episode is { } fe && (f.Season ?? season) is { } fs) outp[f.Path] = new EpisodeKey(fs, fe);
        }
        return outp;
    }
}

/// Boutons de téléchargement d'une saison.
public sealed record SeasonPlan
{
    /// « Télécharger la saison » : un pack, et rien de la saison en route (ce serait en double).
    public bool OfferPack { get; }
    /// « Télécharger les épisodes manquants » : ceux qu'on peut prendre un par un.
    public List<int> Missing { get; }
    /// Peu de manques, ou pas de pack : les épisodes manquants sont l'action principale.
    public bool MissingFirst { get; }

    /// - downloadable : épisodes qui ont une version recommandée.
    public SeasonPlan(IReadOnlyDictionary<int, EpisodeStatus> statuses, bool hasPack, bool seasonBusy, ISet<int> downloadable)
    {
        int gaps = 0, present = 0;
        var takeable = new List<int>();
        foreach (var (e, s) in statuses)
        {
            switch (s)
            {
                case EpisodeStatus.Owned or EpisodeStatus.Sending or EpisodeStatus.Downloading or EpisodeStatus.Arriving: present++; break;
                case EpisodeStatus.Available:
                    gaps++;
                    if (downloadable.Contains(e)) takeable.Add(e);
                    break;
                case EpisodeStatus.InSeasonPack or EpisodeStatus.Unavailable or EpisodeStatus.Unknown: gaps++; break;
            }
        }
        OfferPack = hasPack && !seasonBusy && (statuses.Count == 0 || gaps > 0);
        // rien de la saison et un pack : la saison suffit
        Missing = present == 0 && OfferPack ? [] : takeable.Order().ToList();
        MissingFirst = Missing.Count > 0 && (!OfferPack || gaps <= 3);
    }

    /// Une release par épisode manquant, sans reprendre un épisode déjà couvert par la précédente (E01E02).
    /// `candidates` est trié, la recommandée d'abord.
    public static List<T> Picks<T>(IEnumerable<int> missing, IReadOnlyList<T> candidates, Func<T, IntRange?> episodes)
    {
        var covered = new HashSet<int>();
        var outp = new List<T>();
        foreach (var e in missing.Order())
        {
            if (covered.Contains(e)) continue;
            var found = false;
            T pick = default!;
            foreach (var c in candidates)
            {
                if (episodes(c) is not { } r || !r.Contains(e) || r.Values.Any(covered.Contains)) continue;
                pick = c; found = true; break;
            }
            if (!found || episodes(pick) is not { } rr) continue;
            foreach (var x in rr.Values) covered.Add(x);
            outp.Add(pick);
        }
        return outp;
    }
}

/// L'épisode qui suit celui qu'on regarde, saisons comprises. Calculé au moment voulu, pas figé au lancement :
/// un épisode arrivé entre-temps est vu, deux versions du même épisode ne s'enchaînent pas.
public abstract record NextEpisode
{
    public sealed record InLibrary(MediaFile File) : NextEpisode;
    /// Diffusé, pas dans la bibliothèque.
    public sealed record Missing(EpisodeKey Key) : NextEpisode;
    public sealed record None : NextEpisode;

    /// - files : les fichiers de la même série.
    /// - seasons, episodes : ce que TMDb dit (vides hors ligne).
    public static NextEpisode After(MediaFile current, IEnumerable<MediaFile> files, IReadOnlyList<int> seasons,
                                    IReadOnlyDictionary<int, Dictionary<int, EpisodeInfo>> episodes, string today)
    {
        if (current.Season is not { } s || current.Episode is not { } first) return new None();
        var e = EpisodeRules.Owned([current]).Where(k => k.Season == s).Select(k => k.Episode).DefaultIfEmpty(first).Max();

        var covering = new Dictionary<EpisodeKey, List<MediaFile>>();
        foreach (var f in files.Where(f => f.Path != current.Path))
            foreach (var k in EpisodeRules.Owned([f]))
            {
                if (!covering.TryGetValue(k, out var l)) covering[k] = l = [];
                l.Add(f);
            }

        NextEpisode? File(EpisodeKey k)
        {
            if (!covering.TryGetValue(k, out var list)) return null;
            // plusieurs versions : celle commencée, sinon la même qualité que l'épisode en cours
            var sorted = list.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
            var pick = sorted.FirstOrDefault(f => f.InProgress) ?? sorted.FirstOrDefault(f => f.Quality == current.Quality) ?? sorted.FirstOrDefault();
            return pick == null ? null : new InLibrary(pick);
        }
        NextEpisode Known(EpisodeKey k)
        {
            if (File(k) is { } f) return f;
            var air = episodes.GetValueOrDefault(k.Season)?.GetValueOrDefault(k.Episode)?.AirDate;
            if (air == null || string.CompareOrdinal(air, today) > 0) return new None();
            return new Missing(k);
        }

        if (File(new EpisodeKey(s, e + 1)) is { } next) return next;
        var laterInSeason = covering.Keys.Where(k => k.Season == s && k.Episode > e).Select(k => (int?)k.Episode).Min();

        if (episodes.GetValueOrDefault(s) is { Count: > 0 } list)
        {
            if (list.Keys.Where(n => n > e).Select(n => (int?)n).Min() is { } n1) return Known(new EpisodeKey(s, n1));
            if (laterInSeason is { } n2 && File(new EpisodeKey(s, n2)) is { } f2) return f2;
            if (s <= 0) return new None();
            if (seasons.Where(x => x > s).Select(x => (int?)x).Min() is { } ns)
            {
                if (episodes.GetValueOrDefault(ns)?.Keys.Select(x => (int?)x).Min() is { } n3) return Known(new EpisodeKey(ns, n3));
                return File(new EpisodeKey(ns, 1)) ?? new None();
            }
            return File(new EpisodeKey(s + 1, 1)) ?? new None();
        }
        // TMDb muet : un trou dans la saison est sûr, le reste ne se devine pas
        if (laterInSeason != null) return new Missing(new EpisodeKey(s, e + 1));
        if (s <= 0) return new None();
        return File(new EpisodeKey(s + 1, 1)) ?? new None();
    }
}

/// L'épisode d'avant celui qu'on regarde, dans la bibliothèque (saisons comprises, spéciaux à part).
public static class PreviousEpisode
{
    public static MediaFile? Before(MediaFile current, IEnumerable<MediaFile> files)
    {
        if (current.Season is not { } s || current.Episode is not { } e) return null;
        var start = EpisodeRules.Owned([current]).Where(k => k.Season == s).Select(k => k.Episode).DefaultIfEmpty(e).Min();
        (EpisodeKey Key, MediaFile File)? best = null;
        foreach (var f in files.Where(f => f.Path != current.Path))
        {
            foreach (var k in EpisodeRules.Owned([f]))
            {
                // la saison 0 (spéciaux) ne s'enchaîne pas avec les autres
                if ((k.Season == 0) != (s == 0)) continue;
                if (!(k.Season < s || (k.Season == s && k.Episode < start))) continue;
                if (best is { } b && b.Key > k) continue;
                if (best is { } b2 && b2.Key == k && !(f.InProgress && !b2.File.InProgress)) continue;
                best = (k, f);
            }
        }
        return best?.File;
    }
}

/// Garder la langue choisie d'un épisode à l'autre : mpv ne retient que le numéro de piste, qui change d'un fichier à l'autre.
public sealed record TrackTraits(int Id, string? Language, string? Title, bool Forced = false, bool External = false, int? Channels = null);

public abstract record TrackChoice
{
    public sealed record Track(int Id) : TrackChoice;
    public sealed record Off : TrackChoice;
    /// Rien d'équivalent : on laisse mpv choisir selon les réglages.
    public sealed record Automatic : TrackChoice;

    static readonly Dictionary<string, string> ThreeLetters = new()
    {
        ["fre"] = "fr", ["fra"] = "fr", ["eng"] = "en", ["ger"] = "de", ["deu"] = "de", ["spa"] = "es", ["ita"] = "it", ["jpn"] = "ja",
        ["por"] = "pt", ["kor"] = "ko", ["chi"] = "zh", ["zho"] = "zh", ["dut"] = "nl", ["nld"] = "nl", ["rus"] = "ru", ["ara"] = "ar",
    };

    internal static string? LanguageOf(string? l)
    {
        var b = l?.ToLowerInvariant().Split('-', '_')[0];
        if (string.IsNullOrEmpty(b) || b == "und") return null;
        return ThreeLetters.GetValueOrDefault(b, b);
    }

    static bool Has(string? s, string re) => s != null && System.Text.RegularExpressions.Regex.IsMatch(s.ToLowerInvariant(), re);
    internal static bool ForHearingImpaired(TrackTraits t) => Has(t.Title, @"\bsdh\b|sourds|malentendant|\bcc\b");
    internal static bool ForcedOnly(TrackTraits t) => t.Forced || Has(t.Title, "forced|forc[ée]");
    internal static string? Variant(TrackTraits t)
    {
        if (t.Title == null) return null;
        var m = System.Text.RegularExpressions.Regex.Match(t.Title.ToLowerInvariant(),
            @"\b(vfq|vff|vfi|vf2|vof|ad|audiodescription|commentary|commentaire)\b");
        return m.Success ? m.Value : null;
    }

    /// La piste de `tracks` équivalente à `wanted`. `subtitles` : null voulu = sous-titres coupés.
    public static TrackChoice Matching(TrackTraits? wanted, IEnumerable<TrackTraits> tracks, bool subtitles)
    {
        if (wanted is not { } w) return subtitles ? new Off() : new Automatic();
        var lang = LanguageOf(w.Language);
        var same = tracks.Where(t => LanguageOf(t.Language) == lang).ToList();
        // « forcés seulement » ne devient pas des sous-titres complets
        var pool = subtitles && ForcedOnly(w) ? same.Where(ForcedOnly).ToList() : same;
        int Score(TrackTraits t) =>
            (ForcedOnly(t) == ForcedOnly(w) ? 32 : 0) + (Variant(t) == Variant(w) ? 16 : 0)
            + (ForHearingImpaired(t) == ForHearingImpaired(w) ? 8 : 0) + (t.Title == w.Title ? 4 : 0)
            + (t.Channels == w.Channels ? 2 : 0) + (t.External == w.External ? 1 : 0);
        var best = pool.OrderByDescending(Score).ThenBy(t => t.Id).FirstOrDefault();
        if (best != null) return new Track(best.Id);
        return subtitles && ForcedOnly(w) ? new Off() : new Automatic();
    }
}

/// Pistes choisies pour une série, retenues d'une séance à l'autre (VO sous-titrée, VF…).
/// `Subtitle` null : sous-titres désactivés.
/// `SubtitleOff` : sous-titres désactivés à la main. Sans piste ni ce choix, la langue des préférences décide (les
/// choix enregistrés avant ce champ ne coupent plus les sous-titres).
public sealed record RememberedTracks(TrackTraits? Audio, TrackTraits? Subtitle, bool? SubtitleOff = null)
{
    /// Ce qu'on retient après un changement dans le panneau : `selected`, la piste de sous-titres affichée ;
    /// `subtitleAction`, le changement portait sur les sous-titres (sinon le choix de sous-titres d'avant reste).
    public static RememberedTracks Remembering(TrackTraits? audio, TrackTraits? selected, bool subtitleAction, RememberedTracks? previous)
    {
        if (!subtitleAction) return new(audio, previous?.Subtitle, previous?.SubtitleOff);
        if (selected is { } s)
            // sous-titre externe (en ligne, fichier ajouté) : rien à retrouver dans l'épisode suivant
            return s.External ? new(audio, previous?.Subtitle, false) : new(audio, s, false);
        return new(audio, null, true);
    }
}
