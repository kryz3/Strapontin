using System.Globalization;
using Strapontin.Core;
using Strapontin.Mpv;

namespace Strapontin.Services;

/// Touches du lecteur, indépendantes de Windows (l'app traduit ses codes de touche).
public enum PlayerKey { Space, Left, Right, Up, Down, Back, Escape, Enter, Other }

// Actions appelées par l'interface et le clavier.
public sealed partial class PlayerSession
{
    Debouncer? volumeTimer;

    public void TogglePause() { Player.TogglePause(); Activity(); }

    public void SeekBy(double s)
    {
        Player.SeekRelative(s);
        Activity();
        UiThread.After(TimeSpan.FromSeconds(0.3), PublishNowPlaying);
    }

    /// Mini-lecteur : petite fenêtre toujours au premier plan dans un coin de l'écran ; la même touche la remet comme avant.
    public void ToggleMini()
    {
        if (Model.IsFullScreen) Host.ToggleFullScreen();
        Model.Mini = !Model.Mini;
        if (Model.Mini) Model.EpisodesOpen = false;
        Host.SetMini(Model.Mini);
        Activity();
    }

    public void SeekTo(double s)
    {
        Player.SeekAbsolute(s);
        Model.Position = s;
        Advance();
        UiThread.After(TimeSpan.FromSeconds(0.3), PublishNowPlaying);
    }

    public void SetVolume(double v)
    {
        // régler le volume remet le son, comme dans le lecteur du système
        if (Model.Muted && v > 0) Player.Set("mute", "no");
        Model.Volume = v;
        Player.SetVolume(v);
        ShowVolume(v);
    }

    void ShowVolume(double v)
    {
        Model.VolumeShown = v;
        volumeTimer ??= new Debouncer(TimeSpan.FromSeconds(1.2));
        volumeTimer.Run(() => Model.VolumeShown = null);
    }

    public void SetSpeed(double s)
    {
        Model.Speed = s;
        Player.Set("speed", s.ToString(CultureInfo.InvariantCulture));
        Activity();
    }

    public void RestartFromBeginning()
    {
        Model.ResumedAt = null;
        Player.SeekAbsolute(0, exact: true);
        Activity();
    }

    public void ToggleHelp() { Model.ShowHelp = !Model.ShowHelp; Activity(); }

    public void ToggleMute()
    {
        Player.ToggleMute();
        // l'indicateur bref, comme pour le volume ; l'icône suit l'état renvoyé par mpv
        ShowVolume(Model.Muted ? Model.Volume : 0);
    }

    public void ToggleFullScreen() => Host.ToggleFullScreen();

    public void PlayNext() => MoveToNext(finished: endCard.Visible);

    public void PlayPrevious()
    {
        if (PreviousTarget is { } p) Jump(p.Item);
        else if (PreviousFile is { } f) Jump(f);
        Activity();
    }

    public void PlayEpisode(MediaFile file)
    {
        Model.EpisodesOpen = false;
        Jump(file);
    }

    /// Panneau Épisodes : un épisode qu'on n'a pas en fichier, en streaming.
    public void PlayStreamEpisode(EpisodeKey key)
    {
        if (Model.SeriesId is not { } id || CrossSources(id).GetValueOrDefault(key) is not CrossSource.Source.Stream s) return;
        Model.EpisodesOpen = false;
        Jump(CrossItem(id, key, s).Item);
    }

    public void ToggleEpisodes()
    {
        if (Model.SeriesId == null) return;
        Model.EpisodesOpen = !Model.EpisodesOpen;
        Activity();
    }

    public void PlayNextNow() => MoveToNext(finished: true);

    public void DismissNext()
    {
        if (endCard.Ended) { Close(); return; }
        endCard.Dismiss();
        Publish();
    }

    public void SkipMarker()
    {
        if (markers.Skip(Model.Position) is not { } offer) return;
        Player.SeekAbsolute(offer.Target, exact: true);
        Model.Position = offer.Target;
        Publish();
    }

    /// Entrée : le bouton affiché.
    public bool PrimaryOverlayAction()
    {
        if (Model.Skip != null) { SkipMarker(); return true; }
        if (Model.Next is { Kind: NextCard.KindOf.Ready }) { PlayNextNow(); return true; }
        return false;
    }

    public void HoverTimeline(double? t)
    {
        if ((t == null) != (hoverTime == null)) lastActivity = DateTime.UtcNow;
        if (Model.Scrubbing != (t != null)) Model.Scrubbing = t != null;
        hoverTime = t;
        if (t == null || hoverPending) return;
        hoverPending = true;
        // au plus une demande toutes les 40 ms, toujours la dernière position
        UiThread.After(TimeSpan.FromMilliseconds(40), () =>
        {
            hoverPending = false;
            if (hoverTime is { } last) thumbnails?.Request(last);
        });
    }

    /// La vignette (JPEG) la plus proche de `t` : en attendant la bonne, une voisine (30 s au plus).
    public (int Slot, byte[] Data)? Thumbnail(double t)
    {
        if (thumbnails is not { } engine) return null;
        var wanted = ThumbnailEngine.Slot(t);
        foreach (var d in new[] { 0, -1, 1, -2, 2, -3, 3 })
            if (engine.Image(wanted + d) is { } data) return (wanted + d, data);
        return null;
    }

    public void Select(Track? track, string type)
    {
        if (type == "sub" && track?.Traits.External != true) ForgetOnlineSubtitles();
        Player.Select(track, type);
        UiThread.After(TimeSpan.FromSeconds(0.2), () => { RefreshTracks(); RememberTracks(type == "sub"); });
    }

    /// Le choix de pistes est retenu pour le titre (une série : tous ses épisodes), quelle que soit la source ;
    /// il revient à la prochaine lecture, même un autre jour.
    async void RememberTracks(bool subtitleAction)
    {
        if (CurrentTitle?.MediaKey is not { } key) return;
        var tracks = await Player.Tracks();
        await UiThread.Switch();
        if (!tracks.Any(t => t.Type == "audio")) return;
        TrackTraits? Selected(string type) => tracks.FirstOrDefault(t => t.Type == type && t.Selected)?.Traits;
        SeriesTracks.Set(key, RememberedTracks.Remembering(Selected("audio"), Selected("sub"), subtitleAction, SeriesTracks.Get(key)));
    }

    public async void ToggleInfo()
    {
        if (Model.Info != null) { Model.Info = null; return; }
        var info = await Player.TechInfo();
        await UiThread.Switch();
        Model.Info = info;
    }

    public void ClosePlayer()
    {
        if (Model.IsFullScreen) ToggleFullScreen(); else Close();
    }

    public void Cycle(string what)
    {
        Player.Command("cycle", what);
        UiThread.After(TimeSpan.FromSeconds(0.2), () => { RefreshTracks(); RememberTracks(what is "sid" or "sub"); });
    }

    /// Raccourcis clavier du lecteur ; false si la touche ne nous concerne pas.
    /// - ch : le caractère tapé (sans les modificateurs), pour les touches de lettres et de chiffres.
    public bool HandleKey(PlayerKey key, bool shift, bool ctrl, char? ch)
    {
        Activity();
        switch (key)
        {
            case PlayerKey.Space: TogglePause(); return true;
            case PlayerKey.Left: SeekBy(shift ? -60 : -5); return true;
            case PlayerKey.Right: SeekBy(shift ? 60 : 5); return true;
            case PlayerKey.Down when IsLive: Zap(1); return true;          // direct : ↓ chaîne suivante
            case PlayerKey.Up when IsLive: Zap(-1); return true;          // ↑ chaîne précédente
            case PlayerKey.Back when IsLive: ZapBack(); return true;      // ⌫ : la chaîne d'avant
            case PlayerKey.Down: SetVolume(Math.Max(0, Model.Volume - 5)); return true;
            case PlayerKey.Up: SetVolume(Math.Min(150, Model.Volume + 5)); return true;
            case PlayerKey.Escape:
                // d'abord ce qui est ouvert par-dessus : aide, panneau Épisodes, carte « Épisode suivant »
                if (Model.ShowHelp) ToggleHelp();
                else if (Model.EpisodesOpen) ToggleEpisodes();
                else if (Model.Next != null) DismissNext();
                else ClosePlayer();
                return true;
            case PlayerKey.Enter: return PrimaryOverlayAction();
        }
        // les raccourcis avec Ctrl (Ctrl+W, Ctrl+Q…) restent aux menus
        if (ctrl || ch is not { } c) return false;
        if (IsLive)
        {
            if (char.IsDigit(c)) { TypeDigit(c); return true; }
            if (c == '*') { ToggleFavoriteChannel(); return true; }
        }
        if (c == '?') { ToggleHelp(); return true; }
        switch (char.ToLowerInvariant(c))
        {
            case '[' when !IsLive: SetSpeed(Math.Max(0.5, Model.Speed - 0.25)); break;
            case ']' when !IsLive: SetSpeed(Math.Min(2, Model.Speed + 0.25)); break;
            case '=' when !IsLive: SetSpeed(1); break;
            case 'f': ToggleFullScreen(); break;
            case 'm': ToggleMute(); break;
            case 'n': if (shift) PlayPrevious(); else PlayNext(); break;
            case 'e': ToggleEpisodes(); break;
            case 'p' when shift: ToggleMini(); break;
            // sous-titres : C / Maj+C calage sur la réplique entendue, Z / X décalage (Maj : 1 s)
            case 'c' when !IsLive: StepSubtitle(shift ? -1 : 1); break;
            case 'z' when !IsLive: NudgeSubDelay(shift ? -1 : -0.1); break;
            case 'x' when !IsLive: NudgeSubDelay(shift ? 1 : 0.1); break;
            case 'a': Cycle("audio"); break;
            case 's': Cycle("sub"); break;
            case 'i': ToggleInfo(); break;
            case 'k' or 'p': TogglePause(); break;
            default: return false;
        }
        return true;
    }

    // MARK: - Copie d'essai

    /// Commandes du harnais : mêmes fonctions que les boutons et les touches.
    public async void Trial(string raw)
    {
        if (!Essai.Enabled) return;
        var p = raw.Split('=', 2);
        var value = p.Length > 1 ? p[1] : "";
        static double? D(string v) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        switch (p[0])
        {
            case "seek": if (D(value) is { } t) Player.SeekAbsolute(t, exact: true); break;
            case "seek-fin": if (D(value) is { } t2) Player.SeekAbsolute(Model.Duration - t2, exact: true); break;
            case "pause": Player.Set("pause", value == "non" ? "no" : "yes"); break;
            case "passer": SkipMarker(); break;
            case "entree": PrimaryOverlayAction(); break;
            case "suivant": PlayNext(); break;
            case "precedent": PlayPrevious(); break;
            case "episodes": ToggleEpisodes(); break;
            case "mini": ToggleMini(); break;
            case "zap": Zap(int.TryParse(value, out var z) ? z : 1); break;
            case "reessayer": RetryLive(); break;
            case "episode":   // episode=<nom du fichier> : comme un clic dans le panneau
                if (LibraryStore.Shared.Files.FirstOrDefault(f => f.FileName == value) is { } ef) PlayEpisode(ef);
                break;
            case "maintenant": PlayNextNow(); break;
            case "generique": DismissNext(); break;
            case "aid" or "sid":   // comme un choix dans le panneau Audio et sous-titres
                Player.Set(p[0], value);
                UiThread.After(TimeSpan.FromSeconds(0.3), () => { RefreshTracks(); RememberTracks(p[0] == "sid"); });
                break;
            case "survol":
                Model.ForcedHover = D(value);
                HoverTimeline(D(value));
                break;
            case "controles":
                Model.ControlsVisible = value != "non";
                lastActivity = value != "non" ? DateTime.UtcNow : DateTime.MinValue;
                break;
            case "fermer": Close(); break;
            case "muet": ToggleMute(); break;
            case "volume": if (D(value) is { } v) SetVolume(v); break;
            case "son":   // l'état que montre l'icône
                Essai.Say($"son muet={Model.Muted} volume={(int)Model.Volume} icone={VolumeIcon.Glyph(Model.Volume, Model.Muted)}");
                break;
            case "versions":   // les versions proposées, et celle qu'on lit
                Essai.Say($"versions [{string.Join(" | ", Model.Versions.Select(o => (o.Id == Model.CurrentVersion ? "*" : "") + o.Label))}] sous-titres={Model.SubTracks.Count}");
                break;
            case "version":   // version=<n> : comme un clic dans la colonne Version
                if (int.TryParse(value, out var n) && n < Model.Versions.Count) SelectVersion(Model.Versions[n].Id);
                break;
            case "etat":
            {
                var tracks = await Player.Tracks();
                var vo = await Player.GetAsync("current-vo");
                var drops = await Player.GetAsync("frame-drop-count");
                await UiThread.Switch();
                if (index >= queue.Count) return;
                static string Span(Marker? m) => m is { } x
                    ? string.Create(CultureInfo.InvariantCulture, $"{x.Span.Start:0.0}-{x.Span.End:0.0}/{x.Source}") : "-";
                var chosen = tracks.Where(t => t.Selected).Select(t => $"{t.Type}={t.Id}:{t.Traits.Language ?? "-"}:{t.Traits.Title ?? "-"}");
                var card = Model.Next is { } c ? $"{c.Kind} {c.Title} reste={c.SecondsLeft?.ToString(CultureInfo.InvariantCulture) ?? "-"} fin={c.Ended}" : "-";
                var live = Model.Live is { } l ? $"{l.Name} reconnexion={l.Reconnecting} panne={l.Failed}" : "-";
                Essai.Say(string.Join(" ",
                    Path.GetFileName(queue[index].Path),
                    string.Create(CultureInfo.InvariantCulture, $"pos={Model.Position:0.0}/{Model.Duration:0.0}"),
                    $"pause={Model.Paused} vo={vo ?? "-"} perdues={drops ?? "-"}",
                    $"recap={Span(markers.Recap)} intro={Span(markers.Intro)} generique={Span(markers.Credits)}",
                    $"skip={(Model.Skip is { } s ? s.Kind.ToString() : "-")}",
                    $"carte={card}",
                    $"pistes={string.Join(",", chosen)}",
                    $"precedent={Model.HasPrevious} episodes={Model.EpisodesOpen}",
                    $"direct={live}",
                    $"mini={Model.Mini} fenetre={Host.WindowInfo}"));
                break;
            }
        }
    }
}
