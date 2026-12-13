using Strapontin.Core;

namespace Strapontin.Services;

/// Les téléchargements du moteur, rattachés à leurs fiches : affichés sur les affiches de la bibliothèque
/// (pas d'onglet à part). Le lien torrent ↔ fiche est gardé dans downloads.json, il survit au redémarrage.
public sealed class DownloadsModel : Observable
{
    public static DownloadsModel Shared { get; } = new();

    List<Torrent> torrents = [];
    List<DownloadEntry> entries = [];
    readonly DownloadLinkBook book;
    string? error;

    public IReadOnlyList<Torrent> Torrents => torrents;
    public IReadOnlyList<DownloadEntry> Entries => entries;
    public DownloadLinkBook Book => book;
    public string? Error { get => error; set => Set(ref error, value); }

    readonly Dictionary<string, double> lastProgress = [];
    // Interface optimiste : chaque action se voit tout de suite, avant la réponse du moteur, puis se réconcilie
    // (ou revient en arrière avec un message si le moteur refuse).
    /// Téléchargements lancés que le moteur ne liste pas encore : affiche « Préparation » en attendant.
    Dictionary<string, Torrent> starting = [];
    /// État affiché en attendant la confirmation (pause / reprise).
    readonly Dictionary<string, string> stateOverride = [];
    /// Retirés de l'affichage tout de suite (annulation).
    HashSet<string> hidden = [];
    /// Quand chaque torrent a été vu se terminer, pour « Ajout à la bibliothèque… » (le temps du scan seulement).
    readonly Dictionary<string, DateTime> finishedAt = [];
    Repeater? loop;
    string configKey = "";
    bool identifying, fillingMedia, listedOnce, refreshing;
    readonly string bookPath = AppPaths.File("downloads.json");

    static AppSettings Settings => AppSettings.Shared;
    static TorrentEngine Engine => TorrentEngine.Shared;

    DownloadsModel()
    {
        book = Json.Load<DownloadLinkBook>(bookPath) ?? new DownloadLinkBook();
    }

    public void Start()
    {
        if (loop != null) return;
        // torrents envoyés par une version d'avant (historique de l'indexeur) : rattachés à leur fiche
        book.Seed(TrackerModel.Shared.History);
        SaveBook();
        _ = Refresh();
        loop = new Repeater(TimeSpan.FromSeconds(2), () => _ = Refresh());
    }

    // MARK: lecture pour l'interface

    /// Carte d'une fiche (nil si rien chez le moteur pour elle).
    public DownloadEntry? Entry(string mediaKey) => entries.FirstOrDefault(e => e.MediaKey == mediaKey);
    public DownloadEntry? EntryById(string id) => entries.FirstOrDefault(e => e.Id == id);

    /// Torrents d'une fiche, éventuellement d'une saison (les autres saisons restent sur la carte, pas ici).
    public List<Torrent> TorrentsFor(string mediaKey, int? season = null)
    {
        if (Entry(mediaKey) is not { } e) return [];
        if (season is not { } s) return e.Torrents;
        return e.Torrents.Where(t => (book[t.Hash]?.Season ?? TorrentGuess.Parse(t.Name)?.Season) is not { } x || x == s).ToList();
    }

    /// Tout ce que le moteur a pour cette série, partage compris (suivi automatique : pas de doublon).
    public List<EpisodeTransfer> AllTransfers(string mediaKey) =>
        torrents.Where(t => book[t.Hash]?.MediaKey == mediaKey).Select(t => EpisodeTransfer.Make(t, book[t.Hash])).OfType<EpisodeTransfer>().ToList();

    static bool Under(string path, string dir) =>
        path == dir || path.StartsWith(dir + "/", StringComparison.Ordinal) || path.StartsWith(dir + "\\", StringComparison.Ordinal);

    /// Ce qui est en route vers la bibliothèque, pour l'état des épisodes. Un torrent fini ne compte que tant que
    /// le scan ne l'a pas rangé : un épisode supprimé, ou absent d'un pack, redevient téléchargeable.
    public List<EpisodeTransfer> Transfers(string mediaKey, IReadOnlyList<MediaFile> files) => AllTransfers(mediaKey).Where(x =>
    {
        if (!x.Torrent.IsDone) return true;
        // sans limite de temps, un torrent sans vidéo (archive) ou rangé hors bibliothèque bloquerait l'épisode pour de bon
        if (!finishedAt.TryGetValue(x.Torrent.Hash, out var t) || (DateTime.UtcNow - t).TotalSeconds >= 120) return false;
        var p = x.Torrent.ContentPath;
        return p.Length == 0 || !files.Any(f => Under(f.Path, p));
    }).ToList();

    /// Le téléchargement rattaché d'où vient ce fichier : le scan lui donne cette fiche, sans deviner d'après le nom.
    public (Media Media, string Path, DownloadLink Link)? Origin(string path)
    {
        foreach (var t in torrents.Where(t => t.ContentPath.Length > 0 && Under(path, t.ContentPath)))
            if (book[t.Hash] is { Media: { } m } l) return (m, t.ContentPath, l);
        return null;
    }

    /// Ce qui doit apparaître dans la bibliothèque : en cours, ou fini mais pas encore arrivé dans la bibliothèque.
    public List<DownloadEntry> VisibleEntries(MediaKind? kind = null) => entries.Where(e =>
        (kind == null || e.Kind == kind) && (!e.IsDone || (e.MediaKey is not { } k || LibraryStore.Shared.Item(k) == null))).ToList();

    // MARK: moteur

    async Task<ITorrentClient?> CurrentClient()
    {
        if (!Engine.Available) return null;
        var key = $"{Engine.Current}|{Settings.QbitURL}|{Settings.QbitUser}|{Settings.QbitPassword}";
        if (key != configKey)
        {
            Engine.Reset();
            configKey = key;
            lastProgress.Clear();
        }
        return await Engine.Client();
    }

    /// Juste après un envoi : sans attendre le prochain passage, la fiche affiche la progression tout de suite.
    public void RefreshSoon() => _ = Refresh();

    public async Task Refresh()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            if (await CurrentClient() is not { } c) { await UiThread.Switch(); torrents = []; Rebuild(); return; }
            var list = await c.Torrents();
            await UiThread.Switch();
            Error = null;
            foreach (var t in list)
            {
                // un téléchargement vient de se terminer : on rescanne la bibliothèque
                if (lastProgress.TryGetValue(t.Hash, out var prev) && prev < 1 && t.IsDone)
                {
                    finishedAt[t.Hash] = DateTime.UtcNow;
                    LibraryStore.Shared.Rescan();
                    var link = book[t.Hash];
                    var ep = link?.Season is { } s ? $"S{s:00}" + (link.Episode is { } e ? $"E{e:00}" : "") : null;
                    if (Essai.Enabled) Essai.Say($"notification « {link?.Media?.Title ?? t.Name} » {ep} → {link?.MediaKey ?? "-"}");
                    else AppHooks.Notify?.Invoke(link?.Media?.Title ?? t.Name, ep, link?.MediaKey);
                }
                lastProgress[t.Hash] = t.IsDone ? 1 : t.Progress;
            }
            torrents = list;
            _ = ContentCheck.Shared.Update(list, c);
            if (!listedOnce)
            {
                listedOnce = true;
                book.Prune(list.Select(t => t.Hash.ToLowerInvariant()).ToHashSet());
                SaveBook();
            }
            Rebuild();
            ClaimFinished();
            IdentifyNew();
            FillMissingMedia();
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            // moteur intégré arrêté entre-temps : le prochain passage le relance
            if (e is TransmissionException or HttpRequestException) Engine.Reset();
            Error = e.Message;
        }
        finally { refreshing = false; }
    }

    /// Ce que l'interface montre : la liste du moteur corrigée par les actions en cours.
    List<Torrent> ShownTorrents()
    {
        var list = torrents.Where(t => !hidden.Contains(t.Hash.ToLowerInvariant())).Select(t =>
        {
            if (!stateOverride.TryGetValue(t.Hash.ToLowerInvariant(), out var st) || t.IsDone) return t;
            return t with { State = st, Dlspeed = st == "pausedDL" ? 0 : Math.Max(t.Dlspeed, 0) };
        }).ToList();
        var present = torrents.Select(t => t.Hash.ToLowerInvariant()).ToHashSet();
        list.AddRange(starting.Values.Where(t => !present.Contains(t.Hash) && !hidden.Contains(t.Hash)));
        return list;
    }

    /// Lancement : l'affiche apparaît tout de suite dans « En téléchargement », en « Préparation ».
    public void ShowStarting(string hash, string name, string? savePath)
    {
        var h = hash.ToLowerInvariant();
        if (torrents.Any(t => t.Hash.Equals(h, StringComparison.OrdinalIgnoreCase))) return;
        starting[h] = new Torrent(h, name, 0, "metaDL", 0, 0, 0, savePath ?? "", "", Clock.Now);
        Rebuild();
    }

    /// Lancement refusé par le moteur : l'affiche provisoire disparaît.
    public void DropStarting(string hash)
    {
        if (starting.Remove(hash.ToLowerInvariant())) Rebuild();
    }

    void Rebuild()
    {
        // ce que le moteur confirme n'a plus besoin d'être simulé
        var present = torrents.Select(t => t.Hash.ToLowerInvariant()).ToHashSet();
        starting = starting.Where(kv => !present.Contains(kv.Key) && Clock.Now - kv.Value.AddedOn < 120).ToDictionary();
        hidden = hidden.Where(present.Contains).ToHashSet();
        entries = DownloadBoard.Build(ShownTorrents(), book);
        Raise(nameof(Entries));
        Raise(nameof(Torrents));
    }

    void SaveBook()
    {
        try { Json.Save(bookPath, book); } catch (IOException) { }
    }

    /// Fini : les fichiers arrivés dans la bibliothèque prennent la fiche du téléchargement
    /// (le scan identifie par le nom de fichier, qui peut se tromper ou ne rien trouver).
    void ClaimFinished()
    {
        foreach (var e in entries)
        {
            if (e.Media is not { } m) continue;
            foreach (var t in e.Torrents.Where(t => t.IsDone && t.ContentPath.Length > 0))
            {
                var link = book[t.Hash];
                LibraryStore.Shared.Claim(t.ContentPath, m, link?.Season, link?.Episode);
            }
        }
    }

    // MARK: rattachement aux fiches

    static TMDbClient? TMDb() => Settings.EffectiveTMDbKey.Length == 0 ? null
        : new TMDbClient(Settings.EffectiveTMDbKey, Settings.TMDbLanguage, Settings.OmdbKey);

    /// Torrents ajoutés à la main (ou ailleurs) : on cherche leur fiche d'après leur nom, une fois par nom.
    void IdentifyNew()
    {
        if (identifying || TMDb() is not { } client) return;
        var todo = torrents.Where(book.NeedsIdentification).ToList();
        if (todo.Count == 0) return;
        identifying = true;
        _ = Go();
        async Task Go()
        {
            foreach (var t in todo)
            {
                if (TorrentGuess.Parse(t.Name) is not { } g) continue;
                Media? media = null;
                try
                {
                    var hit = await client.BestMatch(g.Kind, g.Title, g.Year);
                    if (hit == null && g.Kind == MediaKind.Movie && g.Year == null) hit = await client.BestMatch(MediaKind.Tv, g.Title, null);
                    if (hit != null) media = await client.Details(hit.Kind, hit.Id);
                }
                catch (Exception) { continue; }   // réseau : on réessaiera au prochain passage
                await UiThread.Switch();
                book.Identified(t.Hash, t.Name, media, g.Season, g.Episode);
            }
            await UiThread.Switch();
            SaveBook();
            Rebuild();
            identifying = false;
        }
    }

    /// Liens connus par la clé seule (historique de l'indexeur) : la fiche vient de la bibliothèque, d'un suivi, sinon de TMDb.
    void FillMissingMedia()
    {
        var keys = book.KeysWithoutMedia;
        if (keys.Count == 0 || fillingMedia) return;
        fillingMedia = true;
        _ = Go();
        async Task Go()
        {
            foreach (var key in keys)
            {
                if (LibraryStore.Shared.Media.GetValueOrDefault(key) is { } m) { book.Fill(m); continue; }
                if (TrackerModel.Shared.Follows.FirstOrDefault(f => f.Id == key) is { } f) { book.Fill(f.AsMedia()); continue; }
                if (TMDbLink.ParseKey(key) is not { } p || TMDb() is not { } c) continue;
                try { var d = await c.Details(p.Kind, p.Id); await UiThread.Switch(); book.Fill(d); } catch (Exception) { }
            }
            await UiThread.Switch();
            SaveBook();
            Rebuild();
            fillingMedia = false;
        }
    }

    /// Envoi depuis une fiche ou un suivi : la carte porte tout de suite la bonne affiche.
    public void Link(string hash, Media? media, string? mediaKey, int? season, int? episode, int? episodeEnd = null,
                     DownloadSource source = DownloadSource.Manual)
    {
        book.Record(hash, media, mediaKey, season, episode, episodeEnd, source);
        SaveBook();
        Rebuild();
    }

    /// « Rattacher à une fiche… » sur une affiche générique.
    public void Assign(string hash, MediaKind kind, int tmdbId, int? season = null, int? episode = null)
    {
        if (TMDb() is not { } c) return;
        _ = Go();
        async Task Go()
        {
            try
            {
                var m = await c.Details(kind, tmdbId);
                await UiThread.Switch();
                book.Assign(hash, m, season, episode);
                SaveBook();
                Rebuild();
                ClaimFinished();
            }
            catch (Exception e) { await UiThread.Switch(); Error = e.Message; }
        }
    }

    // MARK: actions

    /// Action envoyée au moteur. `rollback` défait ce que l'interface a montré d'avance si le moteur refuse.
    public void Run(Func<ITorrentClient, Task> op, Action? rollback = null, string label = "action")
    {
        var t0 = Perf.Now;
        _ = Go();
        async Task Go()
        {
            try
            {
                if (await CurrentClient() is not { } c)
                {
                    await UiThread.Switch();
                    rollback?.Invoke(); Rebuild();
                    Error = "Choisis un moteur de téléchargement dans les réglages.";
                    return;
                }
                await op(c);
                await UiThread.Switch();
                await Refresh();
            }
            catch (Exception e)
            {
                await UiThread.Switch();
                rollback?.Invoke(); Rebuild();
                Error = e.Message;
            }
            finally { Perf.Log($"{label} : confirmation du moteur", t0); }
        }
    }

    public void Pause(IReadOnlyList<string> hashes) => SetState(hashes, "pausedDL", c => c.Pause(hashes));
    public void Resume(IReadOnlyList<string> hashes) => SetState(hashes, "downloading", c => c.Resume(hashes));

    /// Pause / reprise : l'état change à l'écran tout de suite, la réponse du moteur le confirme ou le défait.
    void SetState(IReadOnlyList<string> hashes, string state, Func<ITorrentClient, Task> op)
    {
        var keys = hashes.Select(h => h.ToLowerInvariant()).ToList();
        foreach (var k in keys) stateOverride[k] = state;
        Rebuild();
        Run(op, () => keys.ForEach(k => stateOverride.Remove(k)), state == "pausedDL" ? "pause" : "reprise");
        // après la confirmation (ou l'échec), le moteur fait foi
        UiThread.After(TimeSpan.FromSeconds(4), () => { keys.ForEach(k => stateOverride.Remove(k)); Rebuild(); });
    }

    /// Annulation : l'affiche disparaît tout de suite ; elle revient si le moteur refuse.
    public void Cancel(IReadOnlyList<string> hashes, bool deleteFiles)
    {
        var keys = hashes.Select(h => h.ToLowerInvariant()).ToList();
        foreach (var k in keys) { hidden.Add(k); starting.Remove(k); }
        Rebuild();
        Run(c => c.Delete(hashes, deleteFiles), () => keys.ForEach(k => hidden.Remove(k)), "annulation");
        if (deleteFiles) LibraryStore.Shared.Rescan();
    }

    /// Ajout à la main : l'empreinte est notée tout de suite, l'affiche apparaît en « Préparation », la fiche est
    /// cherchée d'après le nom.
    public void Add(IReadOnlyList<TorrentPayload> payloads, string? dest)
    {
        var hashes = payloads.Select(p => p.InfoHash()?.ToLowerInvariant()).OfType<string>().ToList();
        foreach (var p in payloads)
        {
            if (p.InfoHash() is not { } h) continue;
            book.RecordManual(h);
            ShowStarting(h, p.DisplayName() ?? "Téléchargement", dest);
        }
        SaveBook();
        Run(async c => { foreach (var p in payloads) await c.Add(p, dest); },
            () => hashes.ForEach(h => starting.Remove(h)), "lancement");
    }

    public void AddLinks(IEnumerable<string> links, string? dest) =>
        Add(links.Select(l => (TorrentPayload)new TorrentPayload.MagnetLink(l)).ToList(), dest);

    public void AddFiles(IEnumerable<string> paths, string? dest) =>
        Add(paths.Select(p =>
        {
            try { return (TorrentPayload)new TorrentPayload.File(File.ReadAllBytes(p), Path.GetFileName(p)); }
            catch (Exception) { return null; }
        }).OfType<TorrentPayload>().ToList(), dest);

    /// Ce qu'on a glissé-déposé ou collé : liens magnet et fichiers .torrent, le reste est ignoré.
    public static (List<string> Links, List<string> Files) Sort(IEnumerable<string> dropped)
    {
        var links = new List<string>();
        var files = new List<string>();
        foreach (var raw in dropped)
            foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) links.Add(line);
                else if (line.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) && File.Exists(line)) files.Add(line);
            }
        return (links, files);
    }
}
