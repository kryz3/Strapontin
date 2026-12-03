using Strapontin.Core;

namespace Strapontin.Services;

/// État de la bibliothèque : fichiers, fiches, scan, surveillance des dossiers.
/// Touché seulement depuis le fil de l'interface (voir UiThread).
public sealed class LibraryStore : Observable
{
    public static LibraryStore Shared { get; } = new();

    List<MediaFile> files = [];
    Dictionary<string, Media> media = [];
    List<LibraryItem> items = [];
    string status = "";
    string? lastError;
    bool isScanning;

    /// Copie à jour des fichiers (ne pas modifier : passer par les méthodes du magasin).
    public IReadOnlyList<MediaFile> Files => files;
    public IReadOnlyDictionary<string, Media> Media => media;
    public IReadOnlyList<LibraryItem> Items => items;
    public string Status { get => status; set => Set(ref status, value); }
    /// Dernière erreur à montrer (clé TMDb refusée, correction impossible…) : à part de l'activité en cours ; elle
    /// s'efface seule après quelques secondes.
    public string? LastError { get => lastError; set => Set(ref lastError, value); }
    public bool IsScanning { get => isScanning; private set => Set(ref isScanning, value); }

    /// Les visuels ont changé sur le disque (retéléchargés) : les vues oublient leurs images en mémoire.
    public event Action? ArtworkChanged;

    public void Report(string message)
    {
        LastError = message;
        UiThread.After(TimeSpan.FromSeconds(9), () => { if (LastError == message) LastError = null; });
    }

    public AppSettings Settings => AppSettings.Shared;
    public string SupportDir { get; } = AppPaths.Data;
    public string CacheDir { get; } = AppPaths.Caches;
    FolderWatcher? watcher;
    Repeater? periodic;
    readonly Debouncer debounce = new(TimeSpan.FromSeconds(2));
    bool scanAgain;

    sealed class Saved
    {
        public List<MediaFile> Files { get; set; } = [];
        public List<Media> Media { get; set; } = [];
    }

    LibraryStore() { Load(); }

    // MARK: persistance

    string DbPath => Path.Combine(SupportDir, "library.json");

    void Load()
    {
        if (Json.Load<Saved>(DbPath) is not { } saved) return;
        files = saved.Files;
        media = [];
        foreach (var m in saved.Media) media.TryAdd(m.Key, m);
        Rebuild();
    }

    readonly SemaphoreSlim saving = new(1, 1);

    void Save()
    {
        var saved = new Saved { Files = files.Select(f => f.Clone()).ToList(), Media = media.Values.ToList() };
        var path = DbPath;
        _ = Task.Run(async () =>
        {
            await saving.WaitAsync();
            try { Json.Save(path, saved); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            finally { saving.Release(); }
        });
    }

    /// Supprimés à l'instant : retirés de l'affichage avant même la fin de la suppression (rendus si elle échoue).
    HashSet<string> hiddenPaths = [];

    public void Hide(IEnumerable<string> paths) { hiddenPaths.UnionWith(paths); Rebuild(); }
    public void Unhide(IEnumerable<string> paths) { hiddenPaths.ExceptWith(paths); Rebuild(); }

    readonly Dictionary<string, string> redirects = [];

    void Rebuild()
    {
        var present = files.Select(f => f.Path).ToHashSet();
        hiddenPaths.IntersectWith(present);
        // des copies : une entrée affichée ne change pas sous les yeux de la vue qui la montre
        var shown = files.Where(f => !hiddenPaths.Contains(f.Path)).Select(f => f.Clone());
        var @new = LibraryItem.Build(shown, media);
        if (@new.Count > 0) Perf.Once("bibliothèque affichée (depuis le lancement)");
        // une entrée qui change d'id (fiche corrigée, enfin identifiée) : les pages ouvertes la suivent
        var moved = LibraryItem.Redirects(items, @new);
        if (moved.Count > 0)
        {
            foreach (var (k, v) in moved) redirects[k] = v;
            // chaînes (A → B puis B → C) : tout pointe vers le dernier
            foreach (var k in redirects.Keys.ToList())
                if (moved.TryGetValue(redirects[k], out var n)) redirects[k] = n;
        }
        items = @new;
        Raise(nameof(Items));
        Raise(nameof(Files));
        Raise(nameof(Media));
    }

    /// Ancien id d'entrée → nouvel id (pour la session).
    public IReadOnlyDictionary<string, string> RedirectMap => redirects;

    /// L'entrée affichée sous cet id, en suivant les redirections.
    public LibraryItem? Resolve(string id)
    {
        if (Item(id) is { } i) return i;
        var seen = new HashSet<string>();
        var cur = id;
        while (redirects.TryGetValue(cur, out var n) && seen.Add(cur))
        {
            if (Item(n) is { } j) return j;
            cur = n;
        }
        return null;
    }

    public string PosterPath(Media m) => Path.Combine(CacheDir, "posters", $"{m.Kind.Raw()}_{m.TmdbId}.jpg");
    public string BackdropPath(Media m) => Path.Combine(CacheDir, "backdrops", $"{m.Kind.Raw()}_{m.TmdbId}.jpg");

    // MARK: démarrage et surveillance

    public void Start()
    {
        // les dossiers par défaut sont créés s'ils n'existent pas encore
        foreach (var f in Settings.Folders.Where(f => !Directory.Exists(f) && AppPaths.DefaultFolders.Contains(f)))
            try { Directory.CreateDirectory(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        FoldersChanged();
        _ = RepairArtwork();
    }

    /// Affiches et fonds absents du disque : retéléchargés (4 à la fois), puis la bibliothèque se redessine.
    public async Task RepairArtwork()
    {
        if (TMDb() is null) return;
        var todo = Artwork.MissingFor(media.Values.ToList(), PosterPath, BackdropPath, File.Exists);
        if (todo.Count == 0) return;
        var t0 = Perf.Now;
        foreach (var chunk in todo.Chunk(4))
            await Task.WhenAll(chunk.Select(m => TMDbClient.DownloadImage(m.Path, m.Size, m.Destination)));
        await UiThread.Switch();
        ArtworkChanged?.Invoke();
        Rebuild();
        Perf.Log($"visuels retéléchargés : {todo.Count}", t0);
    }

    public void FoldersChanged()
    {
        var folders = Settings.Folders.ToList();
        files.RemoveAll(f => !folders.Contains(f.Folder));
        Rebuild();
        watcher?.Dispose();
        watcher = new FolderWatcher(folders, () => UiThread.Post(ScheduleRescan));
        periodic?.Dispose();
        periodic = Settings.RescanMinutes > 0 ? new Repeater(TimeSpan.FromMinutes(Settings.RescanMinutes), () => Rescan()) : null;
        Rescan();
    }

    public void AddFolder(string path)
    {
        if (Settings.Folders.Contains(path)) return;
        Settings.Folders = [.. Settings.Folders, path];
        FoldersChanged();
    }

    public void RemoveFolder(string path)
    {
        Settings.Folders = Settings.Folders.Where(f => f != path).ToList();
        FoldersChanged();
    }

    void ScheduleRescan() => debounce.Run(() => Rescan());

    // MARK: scan + identification

    public void Rescan(bool retryNotFound = false)
    {
        if (retryNotFound)
            for (var i = 0; i < files.Count; i++)
                if (files[i].MatchState == MatchState.NotFound) Mutate(i, f => f.MatchState = MatchState.Pending);
        if (IsScanning) { scanAgain = true; return; }
        IsScanning = true;
        Essai.Say($"scan lancé ({Settings.Folders.Count} dossiers, {files.Count} fichiers connus)");
        _ = RunScan(Settings.Folders.ToList());
    }

    async Task RunScan(List<string> folders)
    {
        try
        {
            var changed = false;
            foreach (var folder in folders)
            {
                Status = $"Scan de {Path.GetFileName(folder.TrimEnd('\\', '/'))}…";
                var found = await Task.Run(() => LibraryScanner.Scan(folder));
                await UiThread.Switch();
                Essai.Say($"scan {folder} : {(found == null ? "inaccessible" : $"{found.Count} vidéos")}");
                if (found == null) continue;   // dossier inaccessible : on ne touche à rien
                var (merged, c) = LibraryScanner.Merge(files, folder, found);
                if (c) { files = merged; changed = true; }
            }
            Essai.Say($"scan terminé : {files.Count} fichiers");
            if (changed)
            {
                PruneMedia();
                Rebuild();
                Save();
            }
            await MatchPending();
        }
        catch (Exception e)
        {
            // jamais en silence : le scan suivant repartira de zéro, mais on sait pourquoi celui-ci s'est arrêté
            await UiThread.Switch();
            LastError = $"Scan interrompu : {e.Message}";
            Essai.Say($"scan interrompu : {e}");
        }
        finally
        {
            await UiThread.Switch();
            Status = "";
            IsScanning = false;
            IntroAnalyzer.Shared.Schedule();
            if (scanAgain) { scanAgain = false; Rescan(); }
        }
    }

    TMDbClient? TMDb() => Settings.EffectiveTMDbKey.Length == 0 ? null
        : new TMDbClient(Settings.EffectiveTMDbKey, Settings.TMDbLanguage, Settings.OmdbKey);

    static string Query(MediaFile f) => $"{f.Kind.Raw()}|{f.GuessTitle.ToLowerInvariant()}|{(f.IsEpisode ? 0 : f.GuessYear ?? 0)}";

    int IndexOf(string path) => files.FindIndex(f => f.Path == path);

    /// Une modification d'un fichier : sur une copie, pour que les entrées déjà affichées ne changent pas en douce.
    void Mutate(int i, Action<MediaFile> change)
    {
        var c = files[i].Clone();
        change(c);
        files[i] = c;
    }

    async Task MatchPending()
    {
        if (TMDb() is not { } client) return;
        var pending = files.Where(f => f.MatchState == MatchState.Pending).Select(f => f.Clone()).ToList();
        if (pending.Count == 0) return;
        var t0 = Perf.Now;
        try
        {
            var cache = new Dictionary<string, string?>();                // recherche -> clé de fiche
            var seasons = new Dictionary<string, Dictionary<int, EpisodeInfo>>();  // "tvId:saison" -> épisodes
            // les fiches distinctes sont cherchées en parallèle (4 à la fois), le rangement des fichiers se fait ensuite
            var queries = new Dictionary<string, (MediaKind Kind, string Title, int? Year)>();
            foreach (var f in pending.Where(f => DownloadsModel.Shared.Origin(f.Path) == null))
                queries.TryAdd(Query(f), (f.Kind, f.GuessTitle, f.GuessYear));
            Exception? fatal = null;
            Status = $"Identification de {pending.Count} fichier{(pending.Count > 1 ? "s" : "")}…";
            var all = queries.ToList();
            var done = 0;
            foreach (var chunk in all.Chunk(4))
            {
                if (fatal != null) break;
                var found = await Task.WhenAll(chunk.Select(async q =>
                {
                    try { return (q.Key, Found: true, Key: await FindMedia(client, q.Value.Kind, q.Value.Title, q.Value.Year), Error: (Exception?)null); }
                    catch (TMDbException e) { return (q.Key, false, (string?)null, e); }
                    catch (Exception) { return (q.Key, false, null, null); }   // réseau coupé : on réessaiera au prochain scan
                }));
                await UiThread.Switch();
                foreach (var r in found)
                {
                    if (r.Found) cache[r.Item1] = r.Key;
                    if (r.Error != null) fatal = r.Error;
                }
                done += chunk.Length;
                Status = $"Identification {done}/{all.Count}";
                Rebuild();
            }
            if (fatal != null) { Report(fatal.Message); Status = ""; Rebuild(); Save(); return; }
            for (var n = 0; n < pending.Count; n++)
            {
                var f = pending[n];
                Status = $"Identification {n + 1}/{pending.Count} : {f.GuessTitle}";
                // vient d'un téléchargement rattaché : sa fiche et son épisode, sans passer par une fiche devinée
                if (DownloadsModel.Shared.Origin(f.Path) is { } o)
                {
                    Claim(o.Path, o.Media, o.Link.Season, o.Link.Episode);
                    continue;
                }
                var q = Query(f);
                try
                {
                    if (!cache.ContainsKey(q)) cache[q] = await FindMedia(client, f.Kind, f.GuessTitle, f.GuessYear);
                    await UiThread.Switch();
                    var idx = IndexOf(f.Path);
                    if (idx < 0) continue;
                    if (cache[q] is not { } key || !media.TryGetValue(key, out var m))
                    {
                        Mutate(idx, x => x.MatchState = MatchState.NotFound);
                        continue;
                    }
                    Mutate(idx, x => { x.MediaKey = key; x.MatchState = MatchState.Matched; });
                    if (m.Kind == MediaKind.Tv && f.Season is { } s)
                    {
                        var sk = $"{m.TmdbId}:{s}";
                        if (!seasons.ContainsKey(sk)) seasons[sk] = await client.SeasonEpisodes(m.TmdbId, s);
                        await UiThread.Switch();
                        idx = IndexOf(f.Path);
                        if (idx >= 0) Apply(f.Episode is { } e ? seasons[sk].GetValueOrDefault(e) : null, idx);
                    }
                }
                catch (TMDbException e)
                {
                    await UiThread.Switch();
                    Report(e.Message);
                    break;
                }
                catch (Exception)
                {
                    await UiThread.Switch();
                    continue;   // réseau coupé : on réessaiera au prochain scan
                }
                if (n % 10 == 9) Rebuild();
            }
            Rebuild();
            Save();
        }
        finally
        {
            Perf.Log($"identification de {pending.Count} fichiers", t0);
            Perf.Once("bibliothèque identifiée (depuis le lancement)");
        }
    }

    void Apply(EpisodeInfo? info, int idx) => Mutate(idx, f =>
    {
        f.EpisodeTitle = info?.Name;
        f.EpisodeOverview = info?.Overview;
        f.StillPath = info?.StillPath;
    });

    async Task<string?> FindMedia(TMDbClient client, MediaKind kind, string title, int? year)
    {
        if (title.Length == 0) return null;
        var hit = await client.BestMatch(kind, title, year);
        if (hit == null && kind == MediaKind.Movie) hit = await client.BestMatch(MediaKind.Tv, title, year);   // fichier mal nommé
        if (hit == null) return null;
        return await StoreMedia(client, hit.Kind, hit.Id);
    }

    /// Garde la fiche (et ses visuels) ; rend sa clé.
    public async Task<string> StoreMedia(TMDbClient client, MediaKind kind, int id)
    {
        var key = Core.Media.MakeKey(kind, id);
        await UiThread.Switch();
        if (media.ContainsKey(key)) return key;
        var m = await client.Details(kind, id);
        await TMDbClient.DownloadImage(m.PosterPath, "w500", PosterPath(m));
        await TMDbClient.DownloadImage(m.BackdropPath, "w1280", BackdropPath(m));
        await UiThread.Switch();
        media[key] = m;
        return key;
    }

    void PruneMedia()
    {
        var used = files.Select(f => f.MediaKey).OfType<string>().ToHashSet();
        media = media.Where(kv => used.Contains(kv.Key)).ToDictionary();
    }

    /// Correction d'une fiche. Interface optimiste : la page bascule tout de suite sur la fiche choisie (titre, année,
    /// affiche du résultat de recherche), la fiche complète arrive ensuite ; si TMDb échoue, tout revient comme avant.
    public async Task Assign(LibraryItem item, MediaKind kind, int tmdbId, TMDbSearchResult? preview = null)
    {
        if (TMDb() is not { } client) return;
        var t0 = Perf.Now;
        var key = Core.Media.MakeKey(kind, tmdbId);
        var before = item.Files.Select(f => IndexOf(f.Path)).Where(i => i >= 0)
            .Select(i => (files[i].Path, files[i].MediaKey, files[i].MatchState)).ToList();
        var hadMedia = media.ContainsKey(key);
        if (!hadMedia && preview is { } p)
        {
            var m = new Media(tmdbId, kind, p.Title) { Year = p.Year, Overview = p.Overview, PosterPath = p.PosterPath };
            media[key] = m;
            _ = Task.Run(async () =>
            {
                await TMDbClient.DownloadImage(p.PosterPath, "w500", PosterPath(m));
                UiThread.Post(() => { ArtworkChanged?.Invoke(); Rebuild(); });
            });
        }
        if (media.ContainsKey(key))
        {
            foreach (var f in item.Files)
                if (IndexOf(f.Path) is var idx and >= 0) Mutate(idx, x => { x.MediaKey = key; x.MatchState = MatchState.Manual; });
            Rebuild();
            Perf.Log("correction de fiche : affiché", t0);
        }
        Status = "Récupération de la fiche…";
        try
        {
            if (!hadMedia) media.Remove(key);   // fiche provisoire : remplacée par la complète
            var stored = await StoreMedia(client, kind, tmdbId);
            var seasons = new Dictionary<int, Dictionary<int, EpisodeInfo>>();
            foreach (var f in item.Files)
            {
                if (IndexOf(f.Path) is var idx and >= 0) Mutate(idx, x => { x.MediaKey = stored; x.MatchState = MatchState.Manual; });
                else continue;
                if (kind == MediaKind.Tv && f.Season is { } s)
                {
                    if (!seasons.ContainsKey(s)) seasons[s] = await client.SeasonEpisodes(tmdbId, s);
                    await UiThread.Switch();
                    if (IndexOf(f.Path) is var j and >= 0) Apply(f.Episode is { } e ? seasons[s].GetValueOrDefault(e) : null, j);
                }
            }
            PruneMedia();
            Rebuild();
            Save();
            Status = "";
            Perf.Log("correction de fiche : fiche complète", t0);
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            // retour en arrière : l'ancienne fiche, et un message discret
            foreach (var (path, oldKey, oldState) in before)
                if (IndexOf(path) is var idx and >= 0) Mutate(idx, x => { x.MediaKey = oldKey; x.MatchState = oldState; });
            if (!hadMedia) media.Remove(key);
            Rebuild();
            Status = "";
            Report($"Fiche non modifiée : {e.Message}");
        }
    }

    readonly HashSet<string> claiming = [];

    static bool Inside(string path, string prefix) =>
        path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal) || path.StartsWith(prefix + "\\", StringComparison.Ordinal);

    /// Téléchargement terminé dont on connaît la fiche : ses fichiers la prennent, avec leur épisode (sauf correction
    /// à la main), même si leur nom aurait mené ailleurs ou nulle part. Appelé à chaque passage : ne fait rien s'il
    /// n'y a rien à changer.
    public void Claim(string pathPrefix, Media m, int? season = null, int? episode = null)
    {
        var prefix = pathPrefix.TrimEnd('/', '\\');
        var inside = files.Where(f => Inside(f.Path, prefix)).ToList();
        if (inside.Count == 0 || claiming.Contains(prefix)) return;
        var place = m.Kind == MediaKind.Tv ? EpisodeRules.Placement(inside, season, episode) : [];
        var paths = inside.Where(f =>
        {
            if (f.MatchState == MatchState.Manual) return false;
            if (f.MediaKey != m.Key) return true;
            return place.TryGetValue(f.Path, out var k) && (k.Season != f.Season || k.Episode != f.Episode);
        }).Select(f => f.Path).ToHashSet();
        if (paths.Count == 0) return;
        claiming.Add(prefix);
        _ = ClaimAsync(prefix, m, inside, place, paths);
    }

    async Task ClaimAsync(string prefix, Media m, List<MediaFile> inside, Dictionary<string, EpisodeKey> place, HashSet<string> paths)
    {
        try
        {
            var client = TMDb();
            if (!media.ContainsKey(m.Key))
            {
                // copie complète de la fiche (genres, distribution…) si possible, sinon celle du téléchargement
                Media full = m;
                if (client != null) try { full = await client.Details(m.Kind, m.TmdbId); } catch (Exception) { }
                await TMDbClient.DownloadImage(full.PosterPath, "w500", PosterPath(full));
                await TMDbClient.DownloadImage(full.BackdropPath, "w1280", BackdropPath(full));
                await UiThread.Switch();
                media[m.Key] = full;
            }
            var infos = new Dictionary<int, Dictionary<int, EpisodeInfo>>();
            if (m.Kind == MediaKind.Tv && client != null)
            {
                var seasons = inside.Where(f => paths.Contains(f.Path))
                    .Select(f => place.TryGetValue(f.Path, out var k) ? k.Season : f.Season).OfType<int>().ToHashSet();
                foreach (var s in seasons)
                    try { infos[s] = await client.SeasonEpisodes(m.TmdbId, s); } catch (Exception) { }
                await UiThread.Switch();
            }
            // par chemin, pas par indice : un scan peut passer pendant les attentes réseau
            for (var i = 0; i < files.Count; i++)
            {
                if (!paths.Contains(files[i].Path) || files[i].MatchState == MatchState.Manual) continue;
                Mutate(i, f =>
                {
                    f.MediaKey = m.Key;
                    f.MatchState = MatchState.Matched;
                    if (place.TryGetValue(f.Path, out var k)) { f.IsEpisode = true; f.Season = k.Season; f.Episode = k.Episode; }
                    if (m.Kind == MediaKind.Movie) f.IsEpisode = false;
                });
                if (m.Kind == MediaKind.Tv && files[i].Season is { } s && files[i].Episode is { } e)
                    Apply(infos.GetValueOrDefault(s)?.GetValueOrDefault(e), i);
            }
            PruneMedia();
            Rebuild();
            Save();
        }
        finally
        {
            await UiThread.Switch();
            claiming.Remove(prefix);
        }
    }

    // MARK: lecture

    /// creditsStart : début du générique s'il est connu (« vu » dès qu'on l'atteint, sinon à 92 %).
    public void SaveProgress(string path, double position, double duration, bool finished, double? creditsStart = null)
    {
        var idx = IndexOf(path);
        if (idx < 0) return;
        var watched = finished || PlaybackMarkers.IsWatched(position, duration, creditsStart);
        Mutate(idx, f =>
        {
            f.Watched = watched;
            f.Position = watched ? 0 : position;
            if (duration > 0) f.Duration = duration;
            f.LastPlayed = Clock.Now;
        });
        Rebuild();
        Save();
    }

    public void SetWatched(IEnumerable<string> paths, bool watched, bool mirror = true)
    {
        var set = paths.ToHashSet();
        var titles = new List<TitleKey>();
        for (var i = 0; i < files.Count; i++)
        {
            if (!set.Contains(files[i].Path)) continue;
            Mutate(i, f => { f.Watched = watched; f.Position = 0; });
            if (mirror && Watch.Key(files[i]) is { } k) titles.Add(k);
        }
        Rebuild();
        Save();
        // « vu » vaut pour le titre, donc aussi pour le streaming
        foreach (var k in titles) Watch.SetWatched(k, watched);
    }

    public LibraryItem? Item(string id) => items.FirstOrDefault(i => i.Id == id);
}
