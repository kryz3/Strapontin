using System.Globalization;
using Strapontin.Core;
using Strapontin.Mpv;

namespace Strapontin.Services;

/// Sous-titres ajoutés (OpenSubtitles ou fichier) : recherche, choix d'un clic, vitesse automatique, décalage à la main,
/// calage sur les voix ; langue retenue par titre. Portage de PlayerController+Subtitles et +Live (Mac).
public sealed partial class PlayerSession
{
    /// Sous-titre ajouté qu'on peut recaler : ses répliques d'origine, la copie qu'on lit, son numéro de piste chez mpv,
    /// et l'analyse du son en cours.
    List<SubtitleCue>? syncCues;
    string? syncFile;
    int? syncTrack;
    CancellationTokenSource? syncTask;

    static string SyncDir
    {
        get
        {
            var dir = Path.Combine(LibraryStore.Shared.CacheDir, "sous-titres", "calage");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// Nouveau titre : plus rien à caler, et le décalage de mpv revient à 0.
    void ResetSubtitleSync()
    {
        syncTask?.Cancel();
        syncTask = null;
        if (syncFile != null) try { File.Delete(syncFile); } catch (IOException) { }
        syncCues = null;
        syncFile = null;
        syncTrack = null;
        Model.SubSync = null;
        Player.Set("sub-delay", "0");
    }

    public void AddSubtitleFile()
    {
        if (Host.PickSubtitleFile() is not { } path) return;
        LoadExternalSubtitle(path, Path.GetFileNameWithoutExtension(path), auto: true);
    }

    /// Ajoute un sous-titre et le sélectionne. Un SRT est relu et réécrit en UTF-8 dans une copie de travail : on peut
    /// ensuite changer sa vitesse ou le caler sur les voix sans toucher à l'original. `subtitleFps` : cadence annoncée
    /// par OpenSubtitles ; `auto` : régler tout seul la vitesse (cadences, durée), sans écoute des voix.
    void LoadExternalSubtitle(string path, string title, double? subtitleFps = null, bool auto = false)
    {
        ResetSubtitleSync();
        List<SubtitleCue> cues;
        try { cues = SRT.Decode(File.ReadAllBytes(path)) is { } text ? SRT.Parse(text) : []; }
        catch (IOException) { cues = []; }
        if (cues.Count >= 5)
        {
            var work = Path.Combine(SyncDir, $"{Guid.NewGuid():N}"[..8] + ".srt");
            try
            {
                File.WriteAllText(work, SRT.Write(cues));
                syncCues = cues;
                syncFile = work;
                Player.Command("sub-add", work, "select", title);
                Model.SubSync = new SubSync(true);
            }
            catch (IOException)
            {
                Player.Command("sub-add", path, "select", title);
                Model.SubSync = new SubSync(false);
            }
        }
        else
        {
            Player.Command("sub-add", path, "select", title);
            Model.SubSync = new SubSync(false);
        }
        RememberSyncTrack();
        UiThread.After(TimeSpan.FromSeconds(0.4), RefreshTracks);
        if (!auto || syncCues == null) return;
        var stream = index < queue.Count && queue[index].Path.Contains("://");
        var file = syncFile;
        _ = AutoRetimeLater(file, subtitleFps, stream);
    }

    async Task AutoRetimeLater(string? file, double? subtitleFps, bool stream)
    {
        var videoFps = await VideoFrameRate(retry: true);
        // durée annoncée par TMDb (épisode, sinon série ; film) : la vidéo est-elle accélérée à 25 i/s ?
        var runtime = await ExpectedRuntime();
        await UiThread.Switch();
        if (syncFile != file || syncCues is not { } cues) return;
        if (SubtitleAligner.AutoRatio(cues, subtitleFps, videoFps, Model.Duration, runtime, stream) is not { } r) return;
        WriteSync(0, r);
        var text = "Vitesse ajustée : " + SubtitleAligner.Label(r);
        if (videoFps is { } vf && SubtitleAligner.StandardFps(vf) is { } v) text += $" (vidéo en {FpsText(v)} i/s)";
        if (Model.SubSync is { } ss) Model.SubSync = ss with { Status = new SubSyncStatus.Done(text) };
    }

    static string FpsText(double v) => v.ToString("0.000", Inv).Replace('.', ',').Replace(",000", "");

    /// Durée annoncée par TMDb pour le titre en cours, en minutes : l'épisode, sinon la durée type de la série ; le film.
    async Task<int?> ExpectedRuntime()
    {
        if (CurrentTitle is not { } t) return null;
        var s = AppSettings.Shared;
        if (s.EffectiveTMDbKey.Length == 0) return null;
        var c = new TMDbClient(s.EffectiveTMDbKey, s.TMDbLanguage, s.OmdbKey);
        try
        {
            if (t.Episode is { } e && (await c.SeasonEpisodes(t.TmdbId, e.Season)).GetValueOrDefault(e.Episode)?.Runtime is { } m) return m;
            if (TitleArt.Shared.Media(t.MediaKey)?.Runtime is { } m2) return m2;
            return (await c.Details(t.Kind, t.TmdbId)).Runtime;
        }
        catch (Exception) { return null; }
    }

    /// Un message sur les sous-titres, bien visible sur la vidéo pendant 10 s.
    void ShowSubNotice(string text)
    {
        if (text.Length == 0) return;
        Model.SubNotice = text;
        UiThread.After(TimeSpan.FromSeconds(10), () => { if (Model.SubNotice == text) Model.SubNotice = null; });
    }

    /// Cadence de la vidéo : celle du conteneur, sinon celle que mpv mesure. `retry` : flux qui démarre, on redemande
    /// une fois quelques secondes plus tard.
    async Task<double?> VideoFrameRate(bool retry = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            foreach (var prop in new[] { "container-fps", "estimated-vf-fps" })
                if (double.TryParse(await Player.GetAsync(prop), NumberStyles.Float, Inv, out var f) && f > 1) return f;
            if (!retry || attempt > 0) return null;
            await Task.Delay(4000);
        }
    }

    /// Le numéro de piste du sous-titre qu'on vient d'ajouter ou de recharger (celui sélectionné).
    async void RememberSyncTrack()
    {
        var v = await Player.GetAsync("sid");
        await UiThread.Switch();
        syncTrack = int.TryParse(v, out var id) ? id : null;
    }

    // MARK: décalage à la main

    /// Z / X (Maj : 1 s) et les boutons du panneau : sous-titres plus tôt (négatif) ou plus tard.
    public void NudgeSubDelay(double d) => SetSubDelay((Model.SubSync?.Delay ?? 0) + d);

    public void SetSubDelay(double d)
    {
        var v = Math.Round(d * 10) / 10;
        Model.SubSync = (Model.SubSync ?? new SubSync(false)) with { Delay = v };
        Player.Set("sub-delay", v.ToString("0.000", Inv));
        ShowDelay(Model.SubSync.Total);
        Activity();
    }

    void ShowDelay(double total)
    {
        Model.SubDelayShown = total;
        UiThread.After(TimeSpan.FromSeconds(1.5), () => { if (Model.SubDelayShown == total) Model.SubDelayShown = null; });
    }

    /// Calage sur ce qu'on entend : 1 = la prochaine réplique s'affiche maintenant (sous-titres en retard), −1 = celle
    /// d'avant (en avance). Commande sub-step de mpv, qui règle sub-delay.
    public async void StepSubtitle(int n)
    {
        Model.SubSync ??= new SubSync(false);
        Player.Command("sub-step", n.ToString(Inv));
        Activity();
        await Task.Delay(150);
        var v = await Player.GetAsync("sub-delay");
        await UiThread.Switch();
        if (!double.TryParse(v, NumberStyles.Float, Inv, out var d) || Model.SubSync is not { } s) return;
        Model.SubSync = s with { Delay = d };
        ShowDelay(Model.SubSync.Total);
    }

    /// Remet le sous-titre tel qu'il a été téléchargé.
    public void ResetSubTiming()
    {
        syncTask?.Cancel();
        if (syncCues != null) WriteSync(0, 1);
        SetSubDelay(0);
        if (Model.SubSync is { } s) Model.SubSync = s with { Status = null };
    }

    public void SetSubRatio(double ratio)
    {
        if (Model.SubSync is not { CanRetime: true } s) return;
        WriteSync(s.Offset, ratio);
    }

    /// Réécrit la copie de travail avec ce décalage et cette vitesse, puis la fait relire par mpv.
    void WriteSync(double offset, double ratio)
    {
        if (syncCues is not { } cues || syncFile is not { } file) return;
        try { File.WriteAllText(file, SRT.Write(SRT.Retime(cues, offset, ratio))); }
        catch (IOException) { return; }
        if (Model.SubSync is { } s) Model.SubSync = s with { Offset = offset, Ratio = ratio };
        // sub-reload remplace la piste (nouveau numéro) et la sélectionne
        if (syncTrack is { } id) Player.Command("sub-reload", id.ToString(Inv)); else Player.Command("sub-reload");
        RememberSyncTrack();
        UiThread.After(TimeSpan.FromSeconds(0.4), RefreshTracks);
    }

    // MARK: resynchro sur les voix

    /// Analyse le son et cale le sous-titre dessus. Fichier : tout le film ; streaming : trois extraits de 40 s.
    public void AutoSyncSubtitle()
    {
        if (syncCues is not { } cues) return;
        AutoSyncSubtitle(SubtitleAligner.Plausible(SubtitleAligner.Ratios.Select(r => r.Ratio).ToList(), cues, Model.Duration), null);
    }

    void AutoSyncSubtitle(List<double> ratios, double? videoFps)
    {
        if (syncCues is not { } cues || index >= queue.Count || Model.Duration <= 60)
        {
            if (Model.SubSync is { } s0) Model.SubSync = s0 with { Status = new SubSyncStatus.Failed("Il faut que la vidéo soit chargée.") };
            return;
        }
        var path = queue[index].Path;
        var remote = path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var aid = Model.AudioTracks.FirstOrDefault(t => t.Selected)?.Id;
        var duration = Model.Duration;
        if (Model.SubSync is { } s) Model.SubSync = s with { Status = new SubSyncStatus.Analysing(null) };
        syncTask?.Cancel();
        var cts = new CancellationTokenSource();
        syncTask = cts;
        _ = Task.Run(async () =>
        {
            var segments = AudioExtractor.Energies(path, aid, remote ? LiveOptions.DefaultUserAgent : null, duration, remote ? 3 : null,
                (i, n) => UiThread.Post(() =>
                {
                    if (Model.SubSync is { Status: SubSyncStatus.Analysing } st) Model.SubSync = st with { Status = new SubSyncStatus.Analysing($"extrait {i}/{n}") };
                }),
                () => cts.IsCancellationRequested);
            var result = segments == null ? null
                : SubtitleAligner.Align(SubtitleAligner.Speech(segments), cues, SubtitleAligner.MaxOffset(duration), ratios);
            if (cts.IsCancellationRequested) return;
            await UiThread.Switch();
            FinishAutoSync(result, videoFps);
        });
    }

    void FinishAutoSync(SubtitleAligner.Result? r, double? videoFps)
    {
        if (Model.SubSync is not { } s) return;
        if (r == null) { Model.SubSync = s with { Status = new SubSyncStatus.Failed("Analyse impossible : son illisible, ou flux interrompu.") }; return; }
        if (r.Score <= 0)
        {
            Model.SubSync = s with { Status = new SubSyncStatus.Failed("Pas de correspondance nette entre les voix et ce sous-titre : essaie-en un autre.") };
            return;
        }
        // déjà au mieux tel quel : on ne touche à rien de plus
        if (!(r.Score > r.UnchangedScore + 0.005 || r.Ratio != s.Ratio))
        {
            Model.SubSync = s with { Status = new SubSyncStatus.Done("Il était déjà calé : rien changé.") };
            return;
        }
        WriteSync(r.Offset, r.Ratio);
        SetSubDelay(0);
        var text = "Calé : " + SubDelayText.Label(r.Offset);
        if (r.Ratio != 1) text += " · vitesse " + SubtitleAligner.Label(r.Ratio);
        if (videoFps is { } vf && SubtitleAligner.StandardFps(vf) is { } v) text += $" (vidéo en {FpsText(v)} i/s)";
        if (Model.SubSync is { } s2) Model.SubSync = s2 with { Status = new SubSyncStatus.Done(text) };
    }

    // MARK: sous-titres en ligne (OpenSubtitles)

    /// « Sous-titres en ligne » : la piste de la vidéo dans la langue voulue d'abord (rien à télécharger, déjà calée) ;
    /// sinon un seul, le meilleur, dans la langue retenue pour ce titre (sinon la première des Réglages), chargé tout
    /// de suite. Un seul téléchargement par clic.
    public void SearchSubtitles()
    {
        var lang = WantedOnlineLanguage;
        if (EmbeddedSubtitle(lang, Model.SubTracks) is { } t)
        {
            if (!t.Selected) Select(t, "sub");
            Model.OnlineSubs = new OnlineSubs.Embedded(t.Label);
            return;
        }
        SearchSubtitles([lang], autoPick: true);
    }

    /// « Chercher quand même en ligne » : la piste de la vidéo ne convient pas.
    public void SearchSubtitlesOnline() => SearchSubtitles([WantedOnlineLanguage], autoPick: true);

    /// Choix de la langue dans le menu : retenue pour ce titre (épisodes suivants compris), puis recherche.
    public void SearchSubtitles(string language)
    {
        if (CurrentTitle?.MediaKey is { } k) OnlineSubtitlePref.Set(k, language);
        SearchSubtitles([language], autoPick: true);
    }

    /// La langue des sous-titres en ligne pour ce titre (« fr », « en »…).
    public string OnlineSubtitleLanguage => WantedOnlineLanguage;

    string WantedOnlineLanguage
    {
        get
        {
            if (CurrentTitle?.MediaKey is { } k && OnlineSubtitlePref.Get(k) is { } saved) return saved;
            return AppSettings.Shared.OnlineSubLangs.Split(',').Select(x => x.Trim().ToLowerInvariant()).FirstOrDefault(x => x.Length > 0) ?? "fr";
        }
    }

    /// `languages` : à la place des langues des Réglages. `autoPick` : charger tout de suite le meilleur ; sinon rien
    /// n'est téléchargé avant un clic (chaque téléchargement compte dans le quota du jour d'OpenSubtitles).
    public async void SearchSubtitles(List<string>? languages, bool autoPick = false)
    {
        var s = AppSettings.Shared;
        if (s.EffectiveOpenSubtitlesKey.Length == 0)
        {
            Model.OnlineSubs = new OnlineSubs.Message("Ajoute une clé OpenSubtitles dans Réglages › Lecture (gratuite sur opensubtitles.com).");
            return;
        }
        var langs = languages ?? s.OnlineSubLangs.Split(',').Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).ToList();
        var title = CurrentTitle;
        var item = index < queue.Count ? queue[index] : null;
        var query = item?.Title ?? "";
        // le nom de la release (fichier et dossier du torrent) : pour préférer les sous-titres de la même version ; pas
        // d'empreinte pour un flux réseau (un fichier ré-encodé ne correspond presque jamais)
        List<string> names = [];
        string? localFile = null;
        if (item?.Path is { } p && !p.Contains("://") && File.Exists(p))
        {
            localFile = p;
            names = [Path.GetFileName(p), Path.GetFileName(Path.GetDirectoryName(p) ?? "")];
        }
        Model.OnlineSubs = new OnlineSubs.Searching();
        if (await OpenSubtitlesAccount.Shared.Client() is not { } client)
        {
            Model.OnlineSubs = new OnlineSubs.Message("Ajoute une clé OpenSubtitles dans Réglages › Lecture (gratuite sur opensubtitles.com).");
            return;
        }
        try
        {
            // la cadence de la vidéo (25 i/s pour beaucoup de flux européens) : on préfère les sous-titres faits pour elle
            var videoFps = await VideoFrameRate();
            var hash = localFile != null ? await Task.Run(() => OpenSubtitlesHash.HashFile(localFile)) : null;
            List<SubtitleResult> hashed = [];
            if (hash != null) try { hashed = await client.SearchHash(hash, langs); } catch (Exception) { }
            List<SubtitleResult> main;
            if (title is { Episode: { } e } t) main = await client.Search(langs, parentTmdbId: t.TmdbId, season: e.Season, episode: e.Episode);
            else if (title is { } t2) main = await client.Search(langs, tmdbId: t2.TmdbId);
            else main = await client.Search(langs, query: query);
            var r = OpenSubtitlesClient.Merge(main, hashed, langs, names, videoFps);
            await UiThread.Switch();
            Model.OnlineSubs = r.Count == 0
                ? new OnlineSubs.Message($"Aucun sous-titre trouvé en {string.Join(", ", langs)}.")
                : new OnlineSubs.Results(r.Take(1).ToList());
            if (autoPick && r.Count > 0) PickOnlineSubtitle(r[0].Id, r[0]);
        }
        catch (Exception ex)
        {
            await UiThread.Switch();
            if (ex.Message.Contains("refusée")) OpenSubtitlesAccount.Shared.TokenRejected();
            Model.OnlineSubs = new OnlineSubs.Message($"Recherche impossible : {ex.Message}");
            if (autoPick) ShowSubNotice($"Sous-titres en ligne : recherche impossible ({ex.Message})");
        }
    }

    /// Un clic dans la liste.
    public void PickOnlineSubtitle(int fileId) =>
        PickOnlineSubtitle(fileId, Model.OnlineSubs is OnlineSubs.Results res ? res.List.FirstOrDefault(x => x.Id == fileId) : null);

    /// Télécharge le sous-titre (gardé en cache), l'affiche, puis règle sa vitesse tout seul.
    async void PickOnlineSubtitle(int fileId, SubtitleResult? picked)
    {
        var name = picked != null ? $"{picked.Language.ToUpperInvariant()} · {picked.Release}" : "En ligne";
        var results = Model.OnlineSubs;
        var dir = Path.Combine(LibraryStore.Shared.CacheDir, "sous-titres");
        var account = OpenSubtitlesAccount.Shared;
        try
        {
            Directory.CreateDirectory(dir);
            var cached = Directory.EnumerateFiles(dir).FirstOrDefault(f => Path.GetFileName(f).StartsWith($"{fileId}-", StringComparison.Ordinal));
            string path;
            if (cached != null) path = cached;
            else
            {
                var client = await account.Client() ?? throw OpenSubtitlesException.Http(401);
                var (data, fileName, remaining, resetAt) = await client.Download(fileId);
                path = Path.Combine(dir, $"{fileId}-{Path.GetFileName(fileName)}");
                await File.WriteAllBytesAsync(path, data);
                await UiThread.Switch();
                account.Note(remaining, resetAt);
                // bientôt plus rien : on prévient avant que ça bloque
                if (remaining is <= 2) ShowSubNotice(account.RemainingText ?? "");
            }
            await UiThread.Switch();
            LoadExternalSubtitle(path, name, picked?.Fps, auto: true);
            // retenu pour la série (ou le film) : l'épisode suivant aura ses sous-titres dans cette langue
            if (CurrentTitle?.MediaKey is { } k && picked?.Language is { } lang) OnlineSubtitlePref.Set(k, lang);
            // la liste reste ouverte, celui chargé coché : on peut en essayer un autre en un clic
            Model.OnlineSubs = results is OnlineSubs.Results ? results : new OnlineSubs.Idle();
            Model.LoadedOnlineSub = fileId;
        }
        catch (Exception ex)
        {
            await UiThread.Switch();
            string text;
            if (ex is OpenSubtitlesException { IsQuota: true } q)
            {
                account.Note(0, q.ResetAt);
                text = char.ToUpperInvariant(q.Message[0]) + q.Message[1..];
                if (!account.Connected) text += ". Avec un compte OpenSubtitles gratuit (Réglages › Lecture) : 20 par jour au lieu de 5.";
            }
            else
            {
                if (ex.Message.Contains("refusée")) account.TokenRejected();
                text = $"Sous-titres en ligne : téléchargement impossible ({ex.Message})";
            }
            Model.OnlineSubs = new OnlineSubs.Message(text);
            ShowSubNotice(text);
        }
    }

    /// Épisode (ou film) qui démarre : des sous-titres en ligne avaient été choisis pour ce titre et la vidéo n'a pas
    /// de piste dans cette langue : on va chercher les mêmes tout seul.
    void RestoreOnlineSubtitles(List<Track> tracks)
    {
        if (CurrentTitle?.MediaKey is not { } k) return;
        if (OnlineSubtitlePref.Get(k) is not { } lang)
        {
            // rien de choisi : une vidéo sans aucun sous-titre, dont le son n'est pas dans la langue voulue
            // (VO anglaise sans sous-titres, courant) → on va chercher les sous-titres en ligne tout de suite
            var want = WantedOnlineLanguage;
            var hasSubs = tracks.Any(x => x.Type == "sub");
            var audios = tracks.Where(x => x.Type == "audio").ToList();
            var audioOK = audios.Any(x => OnlineSubtitlePref.Same(want, x.Traits.Language));
            if (!hasSubs && audios.Count > 0 && !audioOK) SearchSubtitles([want], autoPick: true);
            return;
        }
        if (EmbeddedSubtitle(lang, tracks) is { } t)
        {
            if (!t.Selected)
            {
                Player.Set("sid", t.Id.ToString(Inv));
                UiThread.After(TimeSpan.FromSeconds(0.3), RefreshTracks);
            }
            return;
        }
        SearchSubtitles([lang], autoPick: true);
    }

    /// La piste de sous-titres de la vidéo dans cette langue (complète plutôt que « forcés seulement »).
    static Track? EmbeddedSubtitle(string lang, IEnumerable<Track> tracks)
    {
        var same = tracks.Where(t => t.Type == "sub" && !t.Traits.External && OnlineSubtitlePref.Same(lang, t.Traits.Language)).ToList();
        return same.FirstOrDefault(t => !t.Traits.Forced) ?? same.FirstOrDefault();
    }

    /// Un choix fait à la main dans le panneau (piste de la vidéo, ou « Désactivés ») remplace les sous-titres en ligne
    /// retenus pour ce titre.
    void ForgetOnlineSubtitles()
    {
        if (CurrentTitle?.MediaKey is { } k) OnlineSubtitlePref.Set(k, null);
    }
}

/// Langue des sous-titres en ligne choisie pour une série ou un film (même clé que le Mac : onlineSubtitleLanguage).
public static class OnlineSubtitlePref
{
    const string Key = "onlineSubtitleLanguage";

    static Dictionary<string, string> All() => Defaults.Get<Dictionary<string, string>>(Key) ?? [];

    public static string? Get(string mediaKey) => All().GetValueOrDefault(mediaKey);

    public static void Set(string mediaKey, string? language)
    {
        var all = All();
        if (language == null) all.Remove(mediaKey); else all[mediaKey] = language;
        Defaults.Set(Key, all);
    }

    static readonly Dictionary<string, string[]> Aliases = new()
    {
        ["en"] = ["en", "eng"], ["fr"] = ["fr", "fre", "fra"], ["es"] = ["es", "spa"], ["de"] = ["de", "ger", "deu"],
        ["it"] = ["it", "ita"], ["pt"] = ["pt", "por"], ["pt-br"] = ["pt", "por", "pob"], ["nl"] = ["nl", "dut", "nld"],
        ["ja"] = ["ja", "jpn"], ["ko"] = ["ko", "kor"], ["zh-cn"] = ["zh", "chi", "zho"], ["ar"] = ["ar", "ara"], ["ru"] = ["ru", "rus"],
    };

    /// « en » (OpenSubtitles) et « eng » (piste mpv) : même langue ?
    public static bool Same(string code, string? track)
    {
        if (track?.ToLowerInvariant() is not { Length: > 0 } t) return false;
        var c = code.ToLowerInvariant();
        return (Aliases.GetValueOrDefault(c) ?? [c]).Contains(t);
    }
}
