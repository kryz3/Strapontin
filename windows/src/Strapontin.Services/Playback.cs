using Strapontin.Core;
using Strapontin.Mpv;

namespace Strapontin.Services;

/// Ce qu'on lit : un fichier, un flux à la demande, ou une chaîne en direct.
public sealed record PlayItem(string Path, string Title, string? Subtitle, double Start)
{
    /// Chaîne en direct (IPTV) : options de flux, sources de secours, guide.
    public LiveInfo? Live { get; init; }
    /// Film ou épisode à la demande (IPTV) : clé de reprise de lecture.
    public string? ProgressKey { get; init; }

    /// Reprise : la position la plus récente du titre, qu'elle vienne de ce fichier ou du streaming.
    public static PlayItem File(MediaFile f, string title, bool resume)
    {
        string? subtitle = null;
        if (f.Season is { } s && f.Episode is { } e)
            subtitle = $"Saison {s}, épisode {e}" + (f.EpisodeTitle is { } t ? $" · {t}" : "");
        var start = resume ? (Watch.Key(f) is { } k ? Watch.Resume(k) : (f.Watched ? 0 : f.Position)) : 0;
        return new PlayItem(f.Path, title, subtitle, start);
    }

    /// Un épisode en streaming, rattaché à son titre.
    public static PlayItem Stream(string url, string title, TitleKey key)
    {
        // le nom de l'épisode vient de TMDb, comme pour un fichier
        var sub = key.Episode is { } e
            ? $"Saison {e.Season}, épisode {e.Episode}" + (SeriesModel.Of(key.TmdbId).Info(e.Season, e.Episode)?.Name is { } n ? $" · {n}" : "")
            : null;
        return new PlayItem(url, title, sub, Watch.Resume(key)) { ProgressKey = Watch.StreamKey(key) };
    }
}

public sealed record LiveInfo(IPTVEntry Entry, List<string> Alternates, string UserAgent, string Referer)
{
    /// Qualités de la chaîne (4K, FHD, HD…), la meilleure d'abord ; celle qu'on lit.
    public List<ChannelVariant> Variants { get; init; } = [];
    public string? VariantId { get; init; }
}

/// Ce que montrent les contrôles pour une chaîne en direct.
public sealed record LiveDisplay(string Name, string? Logo, int? Number, string Group, ProgramGuide.Program? Now,
                                 ProgramGuide.Program? Next, bool Favorite)
{
    public bool Reconnecting { get; init; }
    public bool Failed { get; init; }
    /// Cause dite par le serveur (abonnement expiré, accès refusé) : affichée à la place du message générique.
    public string? FailureReason { get; init; }
    public IReadOnlyList<ChannelVariant> Qualities { get; init; } = [];
    public string? CurrentQuality { get; init; }
    /// Message discret quelques secondes (« Qualité réduite : HD »).
    public string? Notice { get; init; }

    public bool Same(LiveDisplay? o) => o != null && o with { Qualities = Qualities } == this && o.Qualities.SequenceEqual(Qualities);
}

/// La carte « Épisode suivant ».
public sealed record NextCard(NextCard.KindOf Kind, string Label, string Title, string? Still, string? Backdrop, bool Ended)
{
    public enum KindOf
    {
        Ready,
        /// Pas dans la bibliothèque : se télécharge d'ici, quand on connaît la série.
        Missing,
    }
    /// Pour Missing : la série et l'épisode qui manque.
    public int TmdbId { get; init; }
    public EpisodeKey Episode { get; init; }
    public int? SecondsLeft { get; init; }
    public double? Fraction { get; init; }
    public double? SceneAfter { get; init; }
    /// Une scène suit le générique : juste un petit bouton, la scène reste visible.
    public bool Compact { get; init; }
}

public sealed record VersionOption(string Id, string Label, string Detail);

/// Sous-titres en ligne : recherche en cours, résultats, ou message.
public abstract record OnlineSubs
{
    public sealed record Idle : OnlineSubs;
    public sealed record Searching : OnlineSubs;
    public sealed record Results(List<SubtitleResult> List) : OnlineSubs;
    public sealed record Message(string Text) : OnlineSubs;
    /// La vidéo a déjà sa piste dans la langue voulue : elle est choisie (libellé), on ne va pas en ligne.
    public sealed record Embedded(string Label) : OnlineSubs;
}

/// Calage du sous-titre ajouté (téléchargé ou choisi sur le disque). `CanRetime` : SRT relu par nos soins (vitesse et
/// calage sur les voix possibles), sinon décalage seul. `Offset`/`Ratio` : écrits dans la copie lue par mpv ;
/// `Delay` : décalage en plus, réglé à la main (sub-delay de mpv).
public sealed record SubSync(bool CanRetime, double Offset = 0, double Ratio = 1, double Delay = 0, SubSyncStatus? Status = null)
{
    public double Total => Offset + Delay;
}

public abstract record SubSyncStatus
{
    /// `Step` : où en est l'écoute (« extrait 2/3 »).
    public sealed record Analysing(string? Step) : SubSyncStatus;
    public sealed record Done(string Text) : SubSyncStatus;
    public sealed record Failed(string Text) : SubSyncStatus;
}

public static class SubDelayText
{
    /// « +0,3 s », « −1,2 s », « 0 s ».
    public static string Label(double d)
    {
        var v = Math.Round(d * 10) / 10;
        if (v == 0) return "0 s";
        return (v > 0 ? "+" : "−") + Math.Abs(v).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture).Replace('.', ',') + " s";
    }
}

/// État affiché par les contrôles de lecture.
public sealed class PlayerModel : Observable
{
    string title = "";
    string? subtitle;
    double position, duration, volume = 100, speed = 1;
    bool paused, controlsVisible = true, hasNext, hasPrevious, episodesOpen, mini, muted, showHelp, isFullScreen, scrubbing;
    int? seriesId;
    EpisodeKey? currentEpisode;
    LiveDisplay? live;
    string? typedNumber, currentVersion, info;
    List<Track> audioTracks = [], subTracks = [];
    List<VersionOption> versions = [];
    OnlineSubs onlineSubs = new OnlineSubs.Idle();
    double? volumeShown, resumedAt, forcedHover;
    List<Chapter> chapters = [];
    SkipOffer? skip;
    NextCard? next;
    int thumbnailsReady;

    public string Title { get => title; set => Set(ref title, value); }
    public string? Subtitle { get => subtitle; set => Set(ref subtitle, value); }
    public double Position { get => position; set => Set(ref position, value); }
    public double Duration { get => duration; set => Set(ref duration, value); }
    public bool Paused { get => paused; set => Set(ref paused, value); }
    public double Volume { get => volume; set => Set(ref volume, value); }
    public bool ControlsVisible { get => controlsVisible; set => Set(ref controlsVisible, value); }
    public bool HasNext { get => hasNext; set => Set(ref hasNext, value); }
    public bool HasPrevious { get => hasPrevious; set => Set(ref hasPrevious, value); }
    /// Série en cours (null pour un film) et épisode affiché : boutons Précédent / Épisodes.
    public int? SeriesId { get => seriesId; set => Set(ref seriesId, value); }
    public EpisodeKey? CurrentEpisode { get => currentEpisode; set => Set(ref currentEpisode, value); }
    public bool EpisodesOpen { get => episodesOpen; set => Set(ref episodesOpen, value); }
    /// Mini-lecteur (petite fenêtre flottante) : contrôles réduits.
    public bool Mini { get => mini; set => Set(ref mini, value); }
    /// Chaîne en direct (null pour un film ou un épisode).
    public LiveDisplay? Live { get => live; set { if (!(value?.Same(live) ?? live == null)) { live = value; Raise(); } } }
    /// Saisie d'un numéro de chaîne en cours (« 1 », « 12 »…).
    public string? TypedNumber { get => typedNumber; set => Set(ref typedNumber, value); }
    public List<Track> AudioTracks { get => audioTracks; set { audioTracks = value; Raise(); } }
    public List<Track> SubTracks { get => subTracks; set { subTracks = value; Raise(); } }
    /// Streaming à la demande : versions du titre en cours, et celle qu'on lit.
    public List<VersionOption> Versions { get => versions; set { versions = value; Raise(); } }
    public OnlineSubs OnlineSubs { get => onlineSubs; set => Set(ref onlineSubs, value); }
    SubSync? subSync;
    int? loadedOnlineSub;
    double? subDelayShown;
    string? subNotice;
    /// Calage du sous-titre ajouté : décalage, vitesse, resynchro sur les voix.
    public SubSync? SubSync { get => subSync; set => Set(ref subSync, value); }
    /// Le sous-titre en ligne chargé en ce moment (coché dans la liste).
    public int? LoadedOnlineSub { get => loadedOnlineSub; set => Set(ref loadedOnlineSub, value); }
    /// Décalage affiché brièvement après un réglage au clavier.
    public double? SubDelayShown { get => subDelayShown; set => Set(ref subDelayShown, value); }
    /// Message sur les sous-titres (quota atteint, vitesse ajustée, erreur), affiché quelques secondes sur la vidéo.
    public string? SubNotice { get => subNotice; set => Set(ref subNotice, value); }
    /// Volume affiché brièvement après un réglage (↑ ↓, molette, curseur).
    public double? VolumeShown { get => volumeShown; set => Set(ref volumeShown, value); }
    public bool Muted { get => muted; set => Set(ref muted, value); }
    /// Vitesse de lecture (1 = normale).
    public double Speed { get => speed; set => Set(ref speed, value); }
    /// « Reprise à 12:34 » : la position reprise, affichée quelques secondes avec « Depuis le début ».
    public double? ResumedAt { get => resumedAt; set => Set(ref resumedAt, value); }
    /// Aide des raccourcis (touche ?).
    public bool ShowHelp { get => showHelp; set => Set(ref showHelp, value); }
    public string? CurrentVersion { get => currentVersion; set => Set(ref currentVersion, value); }
    public string? Info { get => info; set => Set(ref info, value); }
    public bool IsFullScreen { get => isFullScreen; set => Set(ref isFullScreen, value); }
    public List<Chapter> Chapters { get => chapters; set { chapters = value; Raise(); } }
    public SkipOffer? Skip { get => skip; set => Set(ref skip, value); }
    public NextCard? Next { get => next; set => Set(ref next, value); }
    /// Avance quand une vignette arrive.
    public int ThumbnailsReady { get => thumbnailsReady; set => Set(ref thumbnailsReady, value); }
    /// Copie d'essai : survol simulé de la barre de temps.
    public double? ForcedHover { get => forcedHover; set => Set(ref forcedHover, value); }
    /// La souris est sur la barre de temps : la vignette prend la place du titre et de la carte.
    public bool Scrubbing { get => scrubbing; set => Set(ref scrubbing, value); }
}

public static class Playback
{
    /// Lance la lecture d'une entrée (film, ou épisodes à partir de `start`).
    public static void Play(LibraryItem item, MediaFile? start, bool resume)
    {
        if ((start ?? (resume ? item.ResumeTarget : item.NextUp)) is not { } first) return;
        List<MediaFile> files;
        var idx = item.Files.IndexOf(first);
        if (item.Kind == MediaKind.Tv && idx >= 0) files = item.Files.Skip(idx).ToList();
        else files = [first];
        var queue = files.Select((f, i) => PlayItem.File(f, item.Title, i == 0 ? resume : true)).ToList();
        PlayerSession.Play(queue);
    }
}
