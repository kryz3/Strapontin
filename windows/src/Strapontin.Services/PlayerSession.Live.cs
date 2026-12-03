using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Strapontin.Core;

namespace Strapontin.Services;

/// Lecture des chaînes en direct : options de flux, surveillance et réparation automatique, zapping.
/// Versions d'un titre (fichiers, streaming) et sous-titres en ligne.
public sealed partial class PlayerSession
{
    LiveWatchdog watchdog = new();
    bool liveEnded;
    bool liveFailedFlag;
    /// Le direct est arrivé au bout de ce qu'il avait (le lecteur s'est mis en pause tout seul) : à réparer.
    bool liveAtEnd;
    string liveUrl = "";
    int alternateIndex;
    IPTVEntry? previousChannel;
    string? liveNotice;
    /// Sources du titre en cours (colonne « Source » du panneau Audio et sous-titres).
    List<SourceOption> sourceOptions = [];
    Debouncer? noticeTimer, numberTimer;
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static double Now => Clock.Elapsed.TotalSeconds;

    public bool IsLive => index < queue.Count && queue[index].Live != null;

    /// Ouvre une chaîne (depuis « En direct » ou la recherche) dans le lecteur.
    public static void PlayLive(IPTVEntry e)
    {
        var store = IPTVStore.Shared;
        var p = store.Playlist(e);
        var v = store.PreferredVariant(e);
        var item = new PlayItem(v?.Url ?? e.Url, e.Name, e.Group, 0)
        {
            Live = new LiveInfo(e, store.Alternates(e), p?.UserAgent ?? "", p?.Referer ?? "")
            {
                Variants = store.Variants(e),
                VariantId = v?.Id,
            },
        };
        _ = LoadGuide(e);
        if (Current is { IsLive: true } c) { c.SwitchChannel(item); return; }
        Play([item]);
    }

    static async Task LoadGuide(IPTVEntry e)
    {
        await IPTVStore.Shared.LoadShortEPG(e);
        await UiThread.Switch();
        Current?.UpdateLiveDisplay();
    }

    /// Options du lecteur pour ce qu'on ouvre : réglages du direct, ou retour aux réglages normaux.
    void PrepareStream(PlayItem item)
    {
        if (item.Live is { } live)
        {
            foreach (var (k, v) in LiveOptions.Mpv(live.UserAgent, live.Referer)) Player.Set(k, v);
            liveUrl = item.Path;
            alternateIndex = 0;
            watchdog = new LiveWatchdog
            {
                HasLowerBitrate = item.Path.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) || LowerVariant(live.VariantId, live) != null,
                HasAlternate = live.Alternates.Count > 0,
            };
            watchdog.Opened(Now);
            liveEnded = false;
            liveFailedFlag = false;
            liveAtEnd = false;
            IPTVStore.Shared.Played(live.Entry);
            UpdateLiveDisplay();
        }
        else
        {
            foreach (var (k, v) in new[] { ("stream-lavf-o", ""), ("cache", "auto"), ("demuxer-readahead-secs", "1"), ("hls-bitrate", "max"),
                                          ("referrer", ""), ("user-agent", LiveOptions.DefaultUserAgent) })
                Player.Set(k, v);
            Model.Live = null;
        }
    }

    public void UpdateLiveDisplay()
    {
        if (index >= queue.Count || queue[index].Live is not { } live) { Model.Live = null; return; }
        var e = live.Entry;
        var nn = IPTVStore.Shared.NowNext(e);
        Model.Live = new LiveDisplay(e.Name, e.Logo, e.Number, e.Group, nn.Now, nn.Next, IPTVStore.Shared.IsFavorite(e))
        {
            Reconnecting = watchdog.IsRecovering,
            Failed = Model.Live?.Failed ?? false,
            Qualities = live.Variants.Count > 1 ? live.Variants : [],
            CurrentQuality = live.VariantId,
            Notice = liveNotice,
        };
    }

    void SetFailed(bool failed)
    {
        if (Model.Live is { } l) Model.Live = l with { Failed = failed };
    }

    /// Deux fois par seconde : la surveillance du flux.
    async void LiveTick()
    {
        if (closing) return;
        var cache = await Player.GetAsync("demuxer-cache-duration");
        await UiThread.Switch();
        if (closing || !IsLive || (Model.Live?.Failed ?? false)) return;
        var o = new LiveWatchdog.Observation(Now, loaded ? Model.Position : null,
                                             UserPaused: Model.Paused && !liveAtEnd,
                                             CacheSeconds: double.TryParse(cache, NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? c : null,
                                             Ended: liveEnded || liveAtEnd, Failed: liveFailedFlag);
        liveEnded = false;
        liveFailedFlag = false;
        var wasRecovering = watchdog.IsRecovering;
        // copie d'essai « avant » : mesure sans la surveillance (mpv seul)
        var off = Essai.Enabled && Environment.GetEnvironmentVariable("STRAPONTIN_ESSAI_SANS_SURVEILLANCE") != null;
        if (!off && watchdog.Observe(o) is { } a) Recover(a);
        if (wasRecovering && !watchdog.IsRecovering && watchdog.LastRecovery is { } s)
        {
            var text = string.Create(CultureInfo.InvariantCulture, $"réparé en {s:0.0} s");
            LogIncident(text);
            Essai.Say("direct " + text);
        }
        UpdateLiveDisplay();
    }

    void Recover(LiveWatchdog.Action a)
    {
        Essai.Say($"direct action {a}");
        LogIncident(a.ToString());
        switch (a)
        {
            case LiveWatchdog.Action.SeekToLive:
                Player.Command("seek", "100", "absolute-percent");
                break;
            case LiveWatchdog.Action.Reload:
                Reopen(liveUrl);
                break;
            case LiveWatchdog.Action.LowerBitrate:
                // une variante plus légère de la chaîne s'il y en a, sinon le débit le plus bas du flux HLS
                if (queue[index].Live is { } live && LowerVariant(live.VariantId, live) is { } lower)
                {
                    queue[index] = queue[index] with { Live = live with { VariantId = lower.Id } };
                    ShowNotice($"Qualité réduite : {lower.Label}");
                    Reopen(lower.Url);
                }
                else
                {
                    Player.Set("hls-bitrate", "min");
                    Reopen(liveUrl);
                }
                break;
            case LiveWatchdog.Action.AlternateSource:
                if (queue[index].Live?.Alternates is not { Count: > 0 } alts) { Reopen(liveUrl); return; }
                alternateIndex = (alternateIndex + 1) % (alts.Count + 1);
                Reopen(alternateIndex == 0 ? queue[index].Path : alts[alternateIndex - 1]);
                break;
            case LiveWatchdog.Action.GiveUp:
                SetFailed(true);
                break;
        }
    }

    /// Rouvre le flux sans rien demander : position, son et image repartent ensemble (pas de désynchronisation).
    void Reopen(string url)
    {
        loaded = false;
        liveAtEnd = false;
        liveUrl = url;
        Player.Command("loadfile", url, "replace");
        Player.Set("pause", "no");
        watchdog.Opened(Now);
    }

    /// Variante de qualité inférieure (hors secours) à celle qu'on lit.
    public static ChannelVariant? LowerVariant(string? id, LiveInfo live)
    {
        var v = live.Variants.Where(x => !x.Backup).ToList();
        if (v.FirstOrDefault(x => x.Id == id) is not { } cur) return null;
        return v.FirstOrDefault(x => x.Quality < cur.Quality);
    }

    /// Changer de qualité sans quitter le lecteur ; retenu pour cette chaîne.
    public void SelectQuality(string variantId)
    {
        if (index >= queue.Count || queue[index].Live is not { } live || live.Variants.FirstOrDefault(x => x.Id == variantId) is not { } v
            || variantId == live.VariantId) return;
        IPTVStore.Shared.ChooseQuality(variantId, live.Entry);
        queue[index] = queue[index] with { Path = v.Url, Live = live with { VariantId = variantId } };
        watchdog.Reset();
        SetFailed(false);
        Player.Set("hls-bitrate", "max");
        ShowNotice(v.Label);
        Reopen(v.Url);
        UpdateLiveDisplay();
    }

    void ShowNotice(string text)
    {
        liveNotice = text;
        UpdateLiveDisplay();
        noticeTimer ??= new Debouncer(TimeSpan.FromSeconds(3));
        noticeTimer.Run(() => { liveNotice = null; UpdateLiveDisplay(); });
    }

    public void RetryLive()
    {
        watchdog.Reset();
        SetFailed(false);
        Player.Set("hls-bitrate", "max");
        Reopen(queue[index].Path);
    }

    // MARK: zapping

    void SwitchChannel(PlayItem item)
    {
        if (queue[index].Live?.Entry is { } cur && cur.Id != item.Live?.Entry.Id) previousChannel = cur;
        queue = [item];
        index = 0;
        LoadCurrent();
        Activity();
    }

    /// Chaîne suivante (+1) ou précédente (−1) : favoris d'abord s'il y en a, sinon toutes les chaînes par numéro.
    public void Zap(int delta)
    {
        if (queue[index].Live?.Entry is not { } cur) return;
        var store = IPTVStore.Shared;
        var favorites = store.FavoriteChannels;
        var list = favorites.Any(x => x.Id == cur.Id) ? favorites
            : store.Channels.Where(x => store.InCountry(x) || x.Id == cur.Id)
                .OrderBy(x => x.Number ?? int.MaxValue).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
        if (list.Count == 0) return;
        var i = Math.Max(0, list.FindIndex(x => x.Id == cur.Id));
        PlayLive(list[((i + delta) % list.Count + list.Count) % list.Count]);
    }

    public void ZapBack() { if (previousChannel is { } p) PlayLive(p); }

    public void ToggleFavoriteChannel()
    {
        if (queue[index].Live?.Entry is not { } e) return;
        IPTVStore.Shared.ToggleFavorite(e);
        UpdateLiveDisplay();
    }

    /// Saisie d'un numéro : la chaîne s'ouvre 1,5 s après le dernier chiffre.
    public void TypeDigit(char d)
    {
        var typed = (Model.TypedNumber ?? "") + d;
        Model.TypedNumber = typed.Length > 4 ? typed[^4..] : typed;
        numberTimer ??= new Debouncer(TimeSpan.FromSeconds(1.5));
        numberTimer.Run(() =>
        {
            if (!int.TryParse(Model.TypedNumber, out var n)) return;
            Model.TypedNumber = null;
            if (IPTVStore.Shared.Channels.FirstOrDefault(x => x.Number == n) is { } e) PlayLive(e);
        });
        Activity();
    }

    /// Journal local des incidents : chaîne et action, jamais l'adresse ni les identifiants.
    void LogIncident(string what)
    {
        if (queue[index].Live?.Entry.Name is not { } name) return;
        try
        {
            File.AppendAllText(AppPaths.File("iptv-incidents.log"),
                $"{DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)} · {name} · {what}\n");
        }
        catch (IOException) { }
    }

    // MARK: - Versions d'un film ou d'un épisode en streaming

    /// Les sources du titre en cours : fichier(s) téléchargé(s) et versions en streaming. Passer de l'une à l'autre
    /// reprend au même endroit — le secours quand une source bugge. Une seule : affichée pour information.
    async Task LoadVersions()
    {
        if (index >= queue.Count || queue[index].Live != null || CurrentTitle is not { } t) return;
        var path = queue[index].Path;
        var title = SeriesModel.Of(t.TmdbId).Media?.Title ?? queue[index].Title;
        var list = await Sources.All(t, [title], null);
        await UiThread.Switch();
        if (closing || index >= queue.Count || queue[index].Path != path) return;   // on a changé de titre entre-temps
        sourceOptions = list;
        Model.Versions = list.Select(o => new VersionOption(o.Id, o.Label, o.Label)).ToList();
        Model.CurrentVersion = list.FirstOrDefault(o => o.Target == path)?.Id;
    }

    public void SelectVersion(string id)
    {
        if (index >= queue.Count || sourceOptions.FirstOrDefault(o => o.Id == id) is not { } o || CurrentTitle is not { } t) return;
        var position = Model.Position;
        Sources.Remember(o, t, sourceOptions);   // retenu pour ce titre (une série : tous ses épisodes)
        PlayItem item;
        if (o.IsFile)
        {
            if (o.Target == queue[index].Path || LibraryStore.Shared.Files.FirstOrDefault(f => f.Path == o.Target) is not { } f) return;
            item = PlayItem.File(f, queue[index].Title, resume: false);
        }
        else
        {
            if (o.Target == queue[index].Path) return;
            item = PlayItem.Stream(o.Target, queue[index].Title, t);
        }
        // même titre, même position : seule la source change
        SaveProgress(false);
        queue[index] = item with { Start = position };
        Model.CurrentVersion = id;
        LoadCurrent();
    }

    public void AddSubtitleFile()
    {
        if (Host.PickSubtitleFile() is not { } path) return;
        Player.Command("sub-add", path, "select");
        UiThread.After(TimeSpan.FromSeconds(0.5), RefreshTracks);
    }

    // MARK: - Sous-titres en ligne (OpenSubtitles)

    static string Version =>
        Assembly.GetEntryAssembly()?.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0";

    /// Cherche les sous-titres du titre en cours (film, ou série + saison + épisode TMDb), quelle que soit la source.
    public async void SearchSubtitles()
    {
        var s = AppSettings.Shared;
        var key = s.EffectiveOpenSubtitlesKey;
        if (key.Length == 0)
        {
            Model.OnlineSubs = new OnlineSubs.Message("Ajoute une clé OpenSubtitles dans Réglages › Lecture (gratuite sur opensubtitles.com).");
            return;
        }
        var langs = s.OnlineSubLangs.Split(',').Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).ToList();
        var client = new OpenSubtitlesClient(key, $"Strapontin v{Version}");
        var title = CurrentTitle;
        var query = index < queue.Count ? queue[index].Title : "";
        Model.OnlineSubs = new OnlineSubs.Searching();
        try
        {
            List<SubtitleResult> r;
            if (title is { } t && t.Episode is { } e)
                r = await client.Search(langs, parentTmdbId: t.TmdbId, season: e.Season, episode: e.Episode);
            else if (title is { } t2)
                r = await client.Search(langs, tmdbId: t2.TmdbId);
            else
                r = await client.Search(langs, query: query);
            await UiThread.Switch();
            Model.OnlineSubs = r.Count == 0
                ? new OnlineSubs.Message($"Aucun sous-titre trouvé en {string.Join(", ", langs)}.")
                : new OnlineSubs.Results(r.Take(15).ToList());
        }
        catch (Exception ex)
        {
            await UiThread.Switch();
            Model.OnlineSubs = new OnlineSubs.Message($"Recherche impossible : {ex.Message}");
        }
    }

    /// Télécharge le sous-titre choisi (gardé en cache) et l'affiche tout de suite.
    public async void PickOnlineSubtitle(int fileId)
    {
        var client = new OpenSubtitlesClient(AppSettings.Shared.EffectiveOpenSubtitlesKey, $"Strapontin v{Version}");
        var dir = Path.Combine(LibraryStore.Shared.CacheDir, "sous-titres");
        try
        {
            Directory.CreateDirectory(dir);
            var cached = Directory.EnumerateFiles(dir).FirstOrDefault(f => Path.GetFileName(f).StartsWith($"{fileId}-", StringComparison.Ordinal));
            string path;
            if (cached != null) path = cached;
            else
            {
                var (data, name) = await client.Download(fileId);
                path = Path.Combine(dir, $"{fileId}-{Path.GetFileName(name)}");
                await File.WriteAllBytesAsync(path, data);
            }
            await UiThread.Switch();
            Player.Command("sub-add", path, "select");
            await Task.Delay(400);
            await UiThread.Switch();
            RefreshTracks();
            Model.OnlineSubs = new OnlineSubs.Idle();
        }
        catch (Exception ex)
        {
            await UiThread.Switch();
            Model.OnlineSubs = new OnlineSubs.Message($"Téléchargement impossible : {ex.Message}");
        }
    }
}
