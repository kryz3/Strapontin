using System.Globalization;
using Strapontin.Core;
using Strapontin.Mpv;

namespace Strapontin.Services;

/// Ce que l'app fournit au lecteur : la fenêtre vidéo, mpv qui dessine dedans, les contrôles par-dessus.
/// La logique (file, épisode suivant, direct, versions…) est dans `PlayerSession`, testable hors Windows.
public interface IPlayerHost
{
    MpvPlayer Mpv { get; }
    void SetTitle(string title);
    void ToggleFullScreen();
    /// Mini-lecteur : petite fenêtre toujours au premier plan dans un coin de l'écran (false : remise comme avant).
    void SetMini(bool on);
    /// Contrôles masqués : le curseur aussi, jusqu'au prochain mouvement.
    void HideCursor();
    /// Choisir un fichier de sous-titres (null : annulé).
    string? PickSubtitleFile();
    /// Touches multimédia et vignette du système : ce qui joue en ce moment.
    void NowPlaying(string title, string? subtitle, double duration, double position, bool paused);
    /// Ferme les fenêtres ; mpv est déjà arrêté.
    void Closed();
    /// Ramène la fenêtre de la bibliothèque devant.
    void ShowLibrary();
    /// Copie d'essai : la vidéo avec les contrôles par-dessus, en PNG.
    void Snapshot(string path);
    /// Copie d'essai : taille et niveau de la fenêtre.
    string WindowInfo { get; }
}

/// Une séance de lecture : fichier(s) de la bibliothèque, épisodes en streaming ou chaîne en direct.
/// Port du PlayerController du Mac, sans la fenêtre (voir `IPlayerHost`).
public sealed partial class PlayerSession
{
    public static PlayerSession? Current { get; private set; }

    /// Fourni par l'app : crée la fenêtre de lecture pour une séance (titre, options mpv, sortie vidéo).
    public static Func<PlayerSession, string, IReadOnlyList<(string, string)>, string, IPlayerHost>? HostFactory { get; set; }

    public PlayerModel Model { get; } = new();
    public IPlayerHost Host { get; private set; } = null!;
    MpvPlayer Player => Host.Mpv;

    List<PlayItem> queue;
    int index;
    public IReadOnlyList<PlayItem> Queue => queue;
    public PlayItem? Item => index < queue.Count ? queue[index] : null;

    bool finishedCurrent;
    bool closing;
    Repeater? idleTimer, saveTimer;
    DateTime lastActivity = DateTime.UtcNow;

    /// Le fichier en cours est ouvert : sa position et sa durée sont les siennes, pas celles du précédent.
    bool loaded;
    bool changing;
    PlaybackMarkers markers = new();
    EndCard endCard = new();

    abstract record Upcoming
    {
        public sealed record ItemOf(PlayItem Item, MediaFile? File) : Upcoming;
        public sealed record Missing(int TmdbId, EpisodeKey Key) : Upcoming;
        public sealed record Nothing : Upcoming;
    }
    Upcoming upcoming = new Upcoming.Nothing();
    DateTime lastLookup = DateTime.MinValue;
    /// Pistes choisies, à retrouver par langue dans le fichier suivant.
    /// Pistes de l'épisode qu'on quitte, à retrouver dans le suivant. `SubtitleOff` : aucun sous-titre n'était affiché.
    (TrackTraits? Audio, TrackTraits? Subtitle, bool SubtitleOff)? carriedTracks;
    ThumbnailEngine? thumbnails;
    double? hoverTime;
    bool hoverPending;
    int resumeToken;

    PlayerSession(List<PlayItem> queue) { this.queue = queue; }

    public static void Play(List<PlayItem> items)
    {
        Current?.Close();
        if (items.Count == 0) return;
        if (HostFactory is not { } factory) { Essai.Say("lecteur indisponible (pas de fenêtre)"); return; }
        var c = new PlayerSession(items);
        // copie d'essai : pas de son, et pas de fenêtre vidéo sauf essai du vrai rendu
        var trial = Essai.Enabled;
        var vo = trial && !Essai.RealRendering ? "null" : "gpu-next";
        var options = new List<(string, string)>(trial ? Essai.PlayerOptions : []);
        c.Host = factory(c, items[0].Title, options, vo);
        Current = c;
        c.Start();
        c.LoadCurrent();
    }

    void Start()
    {
        Model.Volume = AppSettings.Shared.Volume;
        BindPlayer();
        idleTimer = new Repeater(TimeSpan.FromSeconds(0.5), () => { CheckIdle(); Refresh(); });
        saveTimer = new Repeater(TimeSpan.FromSeconds(10), () => SaveProgress());
    }

    void BindPlayer()
    {
        Player.Time += TimeChanged;
        Player.Duration += d => { Model.Duration = d; PublishNowPlaying(); };
        Player.Mute += m => Model.Muted = m;
        Player.Volume += v => { if (Math.Abs(Model.Volume - v) > 0.5) Model.Volume = v; };
        Player.Pause += p => { Model.Paused = p; Activity(); PublishNowPlaying(); };
        Player.EndOfFile += EndOfFile;
        Player.EndFile += (error, eof) =>
        {
            if (!IsLive) return;
            if (error) liveFailedFlag = true; else if (eof) liveEnded = true;
        };
        Player.LeftEndOfFile += () =>
        {
            if (!endCard.Ended) return;
            endCard.LeftEnd();
            Advance();
        };
        Player.FileLoaded += FileLoaded;
        Player.Shutdown += Close;
    }

    void UpdateTitle()
    {
        if (Item is not { } item) return;
        Host.SetTitle(item.Subtitle is { } s ? $"{item.Title} · {s}" : item.Title);
    }

    public void LoadCurrent()
    {
        var item = queue[index];
        finishedCurrent = false;
        loaded = false;
        changing = false;
        markers = new PlaybackMarkers();
        endCard = new EndCard();
        upcoming = new Upcoming.Nothing();
        lastLookup = DateTime.MinValue;
        Model.Chapters = [];
        Model.Skip = null;
        Model.Next = null;
        Model.Title = item.Title;
        Model.Subtitle = item.Subtitle;
        Model.Position = 0;
        Model.Duration = 0;
        Model.Info = null;
        Model.HasNext = false;
        UpdateTitle();
        UpdateSeriesContext();
        Model.Versions = [];
        Model.CurrentVersion = null;
        Model.OnlineSubs = new OnlineSubs.Idle();
        Model.LoadedOnlineSub = null;
        ResetSubtitleSync();
        if (item.Live == null) _ = LoadVersions();
        StartThumbnails(item.Path);
        var file = CurrentFile;
        IntroAnalyzer.Shared.PlaybackStarted(file);
        if (file != null && SeriesId(file) is { } id && file.Season is { } s) SeriesModel.Of(id).PrepareNext(s);
        if (carriedTracks != null)
        {
            // mpv garderait le numéro de piste, pas la langue
            Player.Set("aid", "auto");
            Player.Set("sid", "auto");
        }
        PrepareStream(item);
        // langues audio et sous-titres : celles choisies pour ce titre, sinon Mes préférences
        var codes = MyPrefs.Shared.TrackCodes(CurrentTitle?.MediaKey);
        Player.Set("alang", codes.Audio);
        Player.Set("slang", codes.Subs);
        Player.Set("subs-with-matching-audio", codes.Matching);
        Player.Load(item.Path, item.Start);
        // un titre commencé reprend où on l'avait laissé ; on le dit, avec de quoi revenir au début
        if (item.Live == null && item.Start > 30)
        {
            Model.ResumedAt = item.Start;
            var shown = item.Start;
            var token = ++resumeToken;
            UiThread.After(TimeSpan.FromSeconds(8), () => { if (token == resumeToken && Model.ResumedAt == shown) Model.ResumedAt = null; });
        }
        else
        {
            Model.ResumedAt = null;
        }
        PublishNowPlaying();
    }

    /// Touches multimédia du système : ce qui joue en ce moment.
    void PublishNowPlaying()
    {
        if (closing) return;
        Host.NowPlaying(Model.Title, Model.Subtitle, Model.Duration, Model.Position, Model.Paused);
    }

    /// Série, épisode en cours et épisode d'avant, pour les boutons et le panneau Épisodes.
    void UpdateSeriesContext()
    {
        var t = CurrentTitle;
        int? id = t is { Kind: MediaKind.Tv } tv ? tv.TmdbId : null;
        Model.SeriesId = id;
        Model.CurrentEpisode = t?.Episode;
        Model.HasPrevious = PreviousTarget != null || PreviousFile != null;
        if (id is { } sid && t?.Episode?.Season is { } s)
        {
            SeriesModel.Of(sid).Show(s);
            // les épisodes en streaming de la série, pour enchaîner d'une source à l'autre
            var series = SeriesModel.Of(sid);
            var title = series.Media?.Title ?? queue[index].Title;
            var year = series.Media?.Year;
            _ = SeriesStreams.Of(sid).Load(sid, [title, series.Media?.OriginalTitle ?? ""], year);
        }
    }

    // MARK: - D'une source à l'autre

    /// Le titre en cours (film ou épisode), qu'on lise un fichier ou du streaming.
    public TitleKey? CurrentTitle
    {
        get
        {
            if (CurrentFile is { } f && Watch.Key(f) is { } k) return k;
            if (index >= queue.Count) return null;
            return queue[index].ProgressKey is { } p ? Watch.TitleFromStreamKey(p) : null;
        }
    }

    /// Sources de chaque épisode de la série : fichiers de la bibliothèque, épisodes en streaming.
    public Dictionary<EpisodeKey, CrossSource.Source> CrossSources(int id)
    {
        var mk = new TitleKey(MediaKind.Tv, id).MediaKey;
        var files = new Dictionary<EpisodeKey, string>();
        foreach (var f in LibraryStore.Shared.Files.Where(f => f.MediaKey == mk))
            if (f.Season is { } s && f.Episode is { } e) files.TryAdd(new EpisodeKey(s, e), f.Path);
        var streams = new Dictionary<EpisodeKey, string>();
        // la version retenue pour la série (ou la meilleure selon Mes préférences), si ses épisodes sont connus
        var st = SeriesStreams.Of(id);
        var preferred = IPTVVOD.Ordered(st.Refs, mk).FirstOrDefault(r => IPTVStore.Shared.Episodes.ContainsKey(r.Id)) ?? st.Ref;
        if (preferred != null)
            foreach (var e in IPTVStore.Shared.Episodes.GetValueOrDefault(preferred.Id) ?? [])
                streams[new EpisodeKey(e.Season, e.Episode)] = e.Url;
        // « le streaming d'abord » choisi pour cette série : un épisode en streaming passe avant son fichier
        if (MyPrefs.Shared.Choice(mk)?.Source == TitleChoice.SourceKind.Stream)
            files = files.Where(kv => !streams.ContainsKey(kv.Key)).ToDictionary();
        return CrossSource.Sources(files, streams);
    }

    /// Épisodes déjà diffusés que TMDb connaît (pour proposer de télécharger celui qui manque).
    List<EpisodeKey> KnownEpisodes(int id)
    {
        var series = SeriesModel.Of(id);
        var today = SeriesModel.Today();
        return series.Episodes.SelectMany(s => s.Value
                .Where(e => e.Value.AirDate is { } d && string.CompareOrdinal(d, today) <= 0)
                .Select(e => new EpisodeKey(s.Key, e.Key)))
            .ToList();
    }

    (PlayItem Item, MediaFile? File) CrossItem(int id, EpisodeKey key, CrossSource.Source source)
    {
        var title = SeriesModel.Of(id).Media?.Title ?? queue[index].Title;
        switch (source)
        {
            case CrossSource.Source.FileSource fs:
                var f = LibraryStore.Shared.Files.First(x => x.Path == fs.Path);
                return (PlayItem.File(f, title, resume: true), f);
            case CrossSource.Source.Stream s:
                return (PlayItem.Stream(s.Url, title, new TitleKey(MediaKind.Tv, id, key)), null);
            default:
                throw new InvalidOperationException();
        }
    }

    /// L'épisode d'avant, quelle que soit sa source.
    (PlayItem Item, MediaFile? File)? PreviousTarget
    {
        get
        {
            if (CurrentTitle is not { Kind: MediaKind.Tv } t || t.Episode is not { } cur) return null;
            if (CrossSource.Previous(cur, CrossSources(t.TmdbId)) is not { } prev) return null;
            return CrossItem(t.TmdbId, prev.Key, prev.Source);
        }
    }

    List<MediaFile> SameSeriesFiles =>
        CurrentFile is { MediaKey: { } key } ? LibraryStore.Shared.Files.Where(f => f.MediaKey == key).ToList() : [];

    MediaFile? PreviousFile => CurrentFile is { } f ? PreviousEpisode.Before(f, SameSeriesFiles) : null;

    /// Passe à un autre fichier tout de suite (épisode précédent, choix dans le panneau), pistes gardées.
    void Jump(MediaFile file) => Jump(PlayItem.File(file, queue[index].Title, resume: true));

    async void Jump(PlayItem item)
    {
        if (changing || closing || item.Path == queue[index].Path) return;
        SaveProgress(false);
        changing = true;
        Model.Next = null;
        var tracks = await Player.Tracks();
        await UiThread.Switch();
        if (closing) return;
        CarryTracks(tracks);
        queue = [.. queue.Take(index + 1), item];
        index++;
        LoadCurrent();
    }

    void CarryTracks(List<Track> tracks)
    {
        TrackTraits? Selected(string type) => tracks.FirstOrDefault(t => t.Type == type && t.Selected)?.Traits;
        if (tracks.Any(t => t.Type == "audio")) carriedTracks = Carried(Selected("audio"), Selected("sub"));
    }

    /// Un sous-titre externe n'existe pas dans l'épisode suivant : ce n'est pas « aucun » (les sous-titres en ligne de
    /// la série y sont redemandés, voir RestoreOnlineSubtitles).
    static (TrackTraits?, TrackTraits?, bool) Carried(TrackTraits? audio, TrackTraits? sub) =>
        sub is { External: true } ? (audio, null, false) : (audio, sub, sub == null);

    // MARK: - Intro, générique, épisode suivant

    MediaFile? CurrentFile
    {
        get
        {
            if (index >= queue.Count) return null;
            var path = queue[index].Path;
            return LibraryStore.Shared.Files.FirstOrDefault(f => f.Path == path);
        }
    }

    static int? SeriesId(MediaFile f) =>
        f.MediaKey is { } key && TMDbLink.ParseKey(key) is { } p && p.Kind == MediaKind.Tv ? p.Id : null;

    MediaSpan? CreditsSpan => markers.Credits?.Span;

    EndCard.NextKind NextState => upcoming switch
    {
        Upcoming.ItemOf => EndCard.NextKind.Ready,
        Upcoming.Missing => EndCard.NextKind.NotOwned,
        _ => EndCard.NextKind.None,
    };

    async void FileLoaded()
    {
        var path = index < queue.Count ? queue[index].Path : "";
        var seriesKey = CurrentTitle?.MediaKey;
        var tracks = await Player.Tracks();
        await UiThread.Switch();
        if (closing) return;
        if (carriedTracks is { } wanted)
        {
            carriedTracks = null;
            Apply(wanted, tracks);
        }
        else if (seriesKey != null && SeriesTracks.Get(seriesKey) is { } saved && tracks.Any(t => t.Type == "audio"))
        {
            // pistes retenues pour cette série lors d'une séance précédente
            Apply((saved.Audio, saved.Subtitle, saved.SubtitleOff == true), tracks);
        }
        RefreshTracks();
        if (index < queue.Count && queue[index].Live == null) RestoreOnlineSubtitles(tracks);
        var (chapters, duration) = await Player.Chapters();
        await UiThread.Switch();
        if (closing || index >= queue.Count || queue[index].Path != path) return;
        Model.Chapters = chapters;
        if (duration > 0) Model.Duration = duration;
        loaded = true;
        Refresh();
    }

    void Apply((TrackTraits? Audio, TrackTraits? Subtitle, bool SubtitleOff) wanted, List<Track> tracks)
    {
        IEnumerable<TrackTraits> Pool(string type) => tracks.Where(t => t.Type == type).Select(t => t.Traits);
        if (TrackChoice.Matching(wanted.Audio, Pool("audio"), subtitles: false) is TrackChoice.Track a)
            Player.Set("aid", a.Id.ToString(CultureInfo.InvariantCulture));
        // ni piste retenue ni « Désactivés » : la langue des préférences choisit (slang), pistes de la vidéo comprises
        if (wanted.Subtitle == null && !wanted.SubtitleOff) return;
        switch (TrackChoice.Matching(wanted.Subtitle, Pool("sub"), subtitles: true))
        {
            case TrackChoice.Track s: Player.Set("sid", s.Id.ToString(CultureInfo.InvariantCulture)); break;
            case TrackChoice.Off: Player.Set("sid", "no"); break;
        }
    }

    void TimeChanged(double t)
    {
        if (!loaded) return;
        Model.Position = t;
        thumbnails?.Follow(t);
        Advance();
    }

    /// Deux fois par seconde : un épisode qui arrive, une analyse qui finit, sont vus en cours de lecture.
    void Refresh()
    {
        if (IsLive) { LiveTick(); return; }
        if (!loaded || closing || changing) return;
        var file = CurrentFile;
        var episodic = file?.Episode != null;
        var m = episodic
            ? new PlaybackMarkers(Model.Chapters, IntroAnalyzer.Shared.Markers(file!), Model.Duration)
            : new PlaybackMarkers();
        if (m != markers) markers = m;
        // toutes les 2 s : relire les numéros d'une longue série coûte un peu
        if ((DateTime.UtcNow - lastLookup).TotalSeconds >= 1.9)
        {
            lastLookup = DateTime.UtcNow;
            upcoming = FindUpcoming(file);
        }
        var ready = upcoming is Upcoming.ItemOf;
        if (Model.HasNext != ready) Model.HasNext = ready;
        if (endCard.Ended) Advance(); else Publish();
    }

    Upcoming FindUpcoming(MediaFile? file)
    {
        var @base = FindUpcomingInLibrary(file);
        // d'une source à l'autre : l'épisode suivant peut être en streaming (ou en fichier après un épisode en streaming)
        if (CurrentTitle is not { Kind: MediaKind.Tv } t || t.Episode is not { } cur) return @base;
        if (CrossSource.Next(cur, KnownEpisodes(t.TmdbId), CrossSources(t.TmdbId)) is not { } next) return @base;
        var (k, src) = next;
        Upcoming cross = src is { } s ? CrossOf(t.TmdbId, k, s) : new Upcoming.Missing(t.TmdbId, k);
        if (file == null) return cross;   // on lit du streaming
        switch (@base)
        {
            case Upcoming.Missing mi when src != null && k.CompareTo(mi.Key) <= 0: return cross;
            case Upcoming.ItemOf { File: { } f } when src != null:
                if (f.Season is { } se && f.Episode is { } ep && k.CompareTo(new EpisodeKey(se, ep)) < 0) return cross;
                return @base;
            case Upcoming.Nothing when src != null: return cross;
            default: return @base;
        }
    }

    Upcoming CrossOf(int id, EpisodeKey k, CrossSource.Source s)
    {
        var (i, f) = CrossItem(id, k, s);
        return new Upcoming.ItemOf(i, f);
    }

    Upcoming FindUpcomingInLibrary(MediaFile? file)
    {
        if (file is not { Season: { } season, Episode: not null })
        {
            // fichiers sans numéro, ou ouverts directement : la file telle quelle
            if (index + 1 >= queue.Count) return new Upcoming.Nothing();
            var item = queue[index + 1];
            return new Upcoming.ItemOf(item, LibraryStore.Shared.Files.FirstOrDefault(f => f.Path == item.Path));
        }
        var store = LibraryStore.Shared;
        var same = store.Files.Where(f => file.MediaKey is { } key
            ? f.MediaKey == key
            : f.MediaKey == null && f.IsEpisode && string.Equals(f.GuessTitle, file.GuessTitle, StringComparison.OrdinalIgnoreCase)).ToList();
        var id = SeriesId(file);
        var series = id is { } i2 ? SeriesModel.Of(i2) : null;
        var known = new Dictionary<int, Dictionary<int, EpisodeInfo>>();
        if (series != null)
            foreach (var s in new[] { season }.Concat(series.TmdbSeasons.Where(x => x > season).Take(1)))
                if (series.Episodes.GetValueOrDefault(s) is { } eps) known[s] = eps;
        switch (NextEpisode.After(file, same, series?.TmdbSeasons ?? [], known, SeriesModel.Today()))
        {
            case NextEpisode.InLibrary l:
                return new Upcoming.ItemOf(PlayItem.File(l.File, queue[index].Title, resume: true), l.File);
            case NextEpisode.Missing m:
                return id is { } sid ? new Upcoming.Missing(sid, m.Key) : new Upcoming.Nothing();
            default:
                return new Upcoming.Nothing();
        }
    }

    void Advance()
    {
        if (!loaded || changing || closing) return;
        var go = endCard.Update(Model.Position, Model.Duration, CreditsSpan, NextState, AppSettings.Shared.AutoplayNext,
                                certain: EndCard.EndsWithCredits(markers.Credits, Model.Duration));
        Publish();
        if (go) MoveToNext(finished: true);
    }

    void Publish()
    {
        var offer = markers.Skip(Model.Position);
        if (Model.Skip != offer) Model.Skip = offer;
        var card = endCard.Visible ? CardContent() : null;
        if (Model.Next != card) Model.Next = card;
    }

    NextCard? CardContent()
    {
        var store = LibraryStore.Shared;
        var backdrop = CurrentFile?.MediaKey is { } mk ? store.Media.GetValueOrDefault(mk)?.BackdropPath : null;
        static string Label(EpisodeKey key) => $"Saison {key.Season}, épisode {key.Episode}";
        NextCard card;
        switch (upcoming)
        {
            case Upcoming.ItemOf(var item, var file):
            {
                var streamTitle = item.ProgressKey is { } p ? Watch.TitleFromStreamKey(p) : null;
                EpisodeKey? key = file is { Season: { } s, Episode: { } e } ? new EpisodeKey(s, e) : streamTitle?.Episode;
                var sid = (file != null ? SeriesId(file) : null) ?? (streamTitle is { Kind: MediaKind.Tv } st ? st.TmdbId : null);
                var info = sid is { } id && key is { } k ? SeriesModel.Of(id).Info(k.Season, k.Episode) : null;
                var name = new[] { file?.EpisodeTitle, info?.Name }.FirstOrDefault(n => !string.IsNullOrEmpty(n));
                card = new NextCard(NextCard.KindOf.Ready, key is { } k1 ? Label(k1) : "",
                                    name ?? (key is { } k2 ? $"Épisode {k2.Episode}" : item.Title),
                                    file?.StillPath ?? info?.StillPath, backdrop, endCard.Ended);
                break;
            }
            case Upcoming.Missing(var id, var key):
            {
                var info = SeriesModel.Of(id).Info(key.Season, key.Episode);
                card = new NextCard(NextCard.KindOf.Missing, Label(key), EpisodeText.Title(info, null, key.Episode),
                                    info?.StillPath, backdrop, endCard.Ended) { TmdbId = id, Episode = key };
                break;
            }
            default:
                return null;
        }
        return card with
        {
            SecondsLeft = endCard.SecondsLeft,
            Fraction = endCard.Fraction,
            SceneAfter = endCard.SceneAfter,
            Compact = endCard.Compact,
        };
    }

    async void MoveToNext(bool finished)
    {
        if (changing || closing || upcoming is not Upcoming.ItemOf(var item, _)) return;
        SaveProgress(finished);
        changing = true;
        finishedCurrent = true;
        Model.Next = null;
        // les pistes choisies, lues avant que le fichier parte
        var tracks = await Player.Tracks();
        await UiThread.Switch();
        if (closing) return;
        CarryTracks(tracks);
        var following = index + 1 < queue.Count ? queue[index + 1] : null;
        if (following?.Path != item.Path)
        {
            // la file du lancement est périmée : l'épisode calculé prend sa place
            queue = [.. queue.Take(index + 1), item];
        }
        else
        {
            queue[index + 1] = item;
        }
        index++;
        LoadCurrent();
    }

    // MARK: - Vignettes

    void StartThumbnails(string path)
    {
        thumbnails?.Stop();
        var engine = new ThumbnailEngine(path, Path.Combine(LibraryStore.Shared.CacheDir, "vignettes"));
        engine.Thumbnail += (slot, _) =>
        {
            if (hoverTime is not { } t || Math.Abs(ThumbnailEngine.Slot(t) - slot) > 3) return;
            Model.ThumbnailsReady++;
        };
        thumbnails = engine;
    }

    public async void RefreshTracks()
    {
        var t = await Player.Tracks();
        await UiThread.Switch();
        Model.AudioTracks = t.Where(x => x.Type == "audio").ToList();
        Model.SubTracks = t.Where(x => x.Type == "sub").ToList();
    }

    public void SaveProgress(bool finished = false)
    {
        if (finishedCurrent || index >= queue.Count || !(Model.Position > 0 || finished)) return;
        if (queue[index].Live != null) return;   // le direct n'a pas de progression
        if (queue[index].ProgressKey is { } key)
        {
            if (Watch.TitleFromStreamKey(key) is { } t)
            {
                // un titre TMDb : streaming et fichiers de la bibliothèque à jour ensemble
                Watch.Save(t, Model.Position, Model.Duration, finished || endCard.Ended);
            }
            else
            {
                IPTVStore.Shared.SaveProgress(key, finished ? Model.Duration : Model.Position, Model.Duration);
            }
            return;
        }
        var path = queue[index].Path;
        LibraryStore.Shared.SaveProgress(path, Model.Position, Model.Duration, finished || endCard.Ended, CreditsSpan?.Start);
        if (LibraryStore.Shared.Files.FirstOrDefault(f => f.Path == path) is { } f && Watch.Key(f) is { } tk)
            Watch.Save(tk, f.Watched ? Model.Duration : Model.Position, Model.Duration, f.Watched, playedPath: path);
    }

    void EndOfFile()
    {
        if (IsLive) { liveEnded = true; liveAtEnd = true; return; }   // un direct ne finit pas : la surveillance s'en occupe
        if (finishedCurrent || !loaded || changing) return;
        upcoming = FindUpcoming(CurrentFile);
        SaveProgress(finished: true);
        switch (endCard.ReachedEnd(NextState, AppSettings.Shared.AutoplayNext))
        {
            case EndCard.AtEnd.PlayNext:
                MoveToNext(finished: true);
                break;
            case EndCard.AtEnd.Close:
                finishedCurrent = true;
                Close();
                break;
            case EndCard.AtEnd.Stay:
                Activity();
                Publish();
                break;
        }
    }

    /// Ferme la lecture : progression sauvegardée, mpv arrêté, fenêtres fermées, retour à la bibliothèque.
    public void Close()
    {
        if (closing) return;
        closing = true;
        SaveProgress();
        finishedCurrent = true;
        idleTimer?.Dispose();
        saveTimer?.Dispose();
        volumeTimer?.Cancel();
        noticeTimer?.Cancel();
        numberTimer?.Cancel();
        thumbnails?.Stop();
        IntroAnalyzer.Shared.PlaybackEnded();
        AppSettings.Shared.Volume = Model.Volume;
        if (Current == this) Current = null;
        // l'arrêt de mpv passe par son fil : jamais d'attente bloquante ici
        Player.Destroy(() =>
        {
            Host.Closed();
            Host.ShowLibrary();
        });
    }

    public bool IsClosing => closing;

    // MARK: - Contrôles affichés / masqués

    public void Activity()
    {
        lastActivity = DateTime.UtcNow;
        if (!Model.ControlsVisible) Model.ControlsVisible = true;
    }

    void CheckIdle()
    {
        if (!Model.ControlsVisible || Model.Paused || Model.EpisodesOpen || hoverTime != null || Model.ForcedHover != null
            || (DateTime.UtcNow - lastActivity).TotalSeconds <= 2.5) return;
        Model.ControlsVisible = false;
        Host.HideCursor();
    }

    /// La fenêtre est passée en plein écran ou en est sortie.
    public void FullScreenChanged(bool on) => Model.IsFullScreen = on;
}
