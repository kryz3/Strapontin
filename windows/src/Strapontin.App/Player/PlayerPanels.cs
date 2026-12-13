using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Strapontin.App.Ui;
using Strapontin.Mpv;

namespace Strapontin.App.Player;

/// Panneau en colonnes : qualité (direct) ou source (à la demande) | audio | sous-titres (et sous-titres en ligne).
sealed class TracksPanel : UserControl
{
    readonly PlayerSession s;
    readonly PlayerModel m;

    public TracksPanel(PlayerSession session, bool live)
    {
        s = session;
        m = session.Model;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (live && m.Live is { Qualities.Count: > 0 } l)
        {
            var col = Column("Qualité");
            foreach (var q in l.Qualities) col.Children.Add(Row(q.Label, q.Id == l.CurrentQuality, () => s.SelectQuality(q.Id)).Tip(q.RawName));
            Add(row, col);
        }
        if (!live && m.Versions.Count > 0)
        {
            var col = Column("Source");
            if (m.Versions.Count == 1)
            {
                col.Children.Add(K.Text(m.Versions[0].Label, 13).Pad(10, 7));
                col.Children.Add(K.Text("Pas d'autre source pour ce titre.", 11, color: Theme.Secondary, wrap: true).Pad(10, 0));
            }
            else
            {
                foreach (var v in m.Versions) col.Children.Add(Row(v.Label, v.Id == m.CurrentVersion, () => s.SelectVersion(v.Id)).Tip(v.Detail));
            }
            Add(row, col);
        }
        Add(row, Tracks("Audio", m.AudioTracks, "audio", allowNone: false, live));
        Add(row, Tracks("Sous-titres", m.SubTracks, "sub", allowNone: true, live), last: true);
        Content = row;
        MinHeight = 160;
        Width = (live && (m.Live?.Qualities.Count ?? 0) > 0) || (!live && m.Versions.Count > 0) ? 720 : 520;
    }

    static void Add(StackPanel row, FrameworkElement col, bool last = false)
    {
        col.Width = double.NaN;
        row.Children.Add(col);
        if (!last) row.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 1, Fill = Theme.White(0.12) });
    }

    static StackPanel Column(string title)
    {
        var col = new StackPanel { Spacing = 2, Padding = new Thickness(14), MinWidth = 220 };
        col.Children.Add(K.Caps(title, 11, Theme.Secondary).Pad(10, 0, 10, 6));
        return col;
    }

    FrameworkElement Tracks(string title, List<Track> tracks, string type, bool allowNone, bool live)
    {
        var col = Column(title);
        var list = new StackPanel { Spacing = 2 };
        if (allowNone) list.Children.Add(Row("Désactivés", !tracks.Any(t => t.Selected), () => s.Select(null, type)));
        foreach (var t in tracks) list.Children.Add(Row(t.Label, t.Selected, () => s.Select(t, type)));
        if (type == "sub" && !live && tracks.Any(t => t.Selected)) SyncSection(list);
        if (tracks.Count == 0 && !allowNone) list.Children.Add(K.Text("Aucune piste", color: Theme.Secondary).Pad(10, 10));
        if (type == "sub" && !live)
        {
            if (tracks.Count == 0) list.Children.Add(K.Text("Ce flux n'a pas de sous-titres.", 11, color: Theme.Secondary).Pad(10, 0));
            list.Children.Add(K.Link("Ajouter un fichier…", s.AddSubtitleFile).Pad(10, 6, 10, 0));
            list.Children.Add(Online());
        }
        col.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
        return col;
    }

    static TextBlock Small(string text) => K.Text(text, 11, color: Theme.Secondary, wrap: true);

    /// Calage : décalage (− / +), vitesse si le sous-titre vient d'une vidéo à une autre cadence, calage sur les voix.
    void SyncSection(StackPanel list)
    {
        var sync = m.SubSync ?? new SubSync(false);
        list.Children.Add(K.Caps("Calage", 10, Theme.Secondary).Pad(10, 8, 10, 0));
        var minus = K.Plain(Icons.Make(Icons.Minus, 12), () => s.NudgeSubDelay(-0.1)).Tip("Plus tôt de 0,1 s (Z ; Maj+Z : 1 s)");
        var plus = K.Plain(Icons.Make(Icons.Add, 12), () => s.NudgeSubDelay(0.1)).Tip("Plus tard de 0,1 s (X ; Maj+X : 1 s)");
        var value = K.Text(SubDelayText.Label(sync.Total), 12, FontWeights.SemiBold);
        value.MinWidth = 52;
        value.TextAlignment = TextAlignment.Center;
        value.VerticalAlignment = VerticalAlignment.Center;
        var line = K.H(6, minus, value, plus);
        if (sync.Total != 0 || sync.Ratio != 1) line.Children.Add(K.Link("Remettre", s.ResetSubTiming, 11).Pad(8, 0, 0, 0));
        list.Children.Add(line.Pad(10, 0, 10, 0));
        list.Children.Add(K.H(10,
            K.Link("◀ Réplique d'avant", () => s.StepSubtitle(-1), 11)
                .Tip("Sous-titres en avance : au moment où la réplique est dite, affiche celle d'avant maintenant (Maj+C)"),
            K.Link("Réplique suivante ▶", () => s.StepSubtitle(1), 11)
                .Tip("Sous-titres en retard : au moment où la réplique est dite, affiche la suivante maintenant (C)")).Pad(10, 0, 10, 0));
        if (!sync.CanRetime) return;

        var menu = new MenuFlyout();
        foreach (var (ratio, label) in SubtitleAligner.Ratios)
        {
            var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = Math.Abs(ratio - sync.Ratio) < 1e-6 };
            item.Click += (_, _) => s.SetSubRatio(ratio);
            menu.Items.Add(item);
        }
        var speed = new DropDownButton
        {
            Content = K.Text("Vitesse : " + SubtitleAligner.Label(sync.Ratio), 12), Flyout = menu,
            Background = Theme.White(0), BorderThickness = new Thickness(0), Padding = new Thickness(10, 4, 10, 4),
        };
        list.Children.Add(speed.Tip("Si l'écart grandit au fil du film : le sous-titre a été fait pour une vidéo à une autre cadence"));
        switch (sync.Status)
        {
            case SubSyncStatus.Analysing a:
                list.Children.Add(K.H(6, K.Spinner(14), K.Text("Écoute des voix…" + (a.Step is { } st ? " " + st : ""), 12)).Pad(10, 2, 10, 0));
                break;
            case SubSyncStatus.Done d:
                list.Children.Add(Small(d.Text).Pad(10, 0, 10, 0));
                list.Children.Add(K.Link("Recaler sur les voix", s.AutoSyncSubtitle).Pad(10, 0, 10, 0));
                break;
            case SubSyncStatus.Failed f:
                list.Children.Add(Small(f.Text).Pad(10, 0, 10, 0));
                list.Children.Add(K.Link("Recaler sur les voix", s.AutoSyncSubtitle).Pad(10, 0, 10, 0));
                break;
            default:
                list.Children.Add(K.Link("Caler sur les voix", s.AutoSyncSubtitle).Pad(10, 0, 10, 0)
                    .Tip("Écoute le son et cale le sous-titre dessus, écart d'images/s compris"));
                break;
        }
    }

    /// « Sous-titres en ligne » : ceux de la vidéo d'abord, sinon OpenSubtitles, meilleur choix pris d'un clic.
    /// Les langues proposées pour les sous-titres en ligne.
    public static readonly (string Code, string Name)[] OnlineLanguages =
    [
        ("fr", "Français"), ("en", "Anglais"), ("es", "Espagnol"), ("de", "Allemand"), ("it", "Italien"),
        ("pt", "Portugais"), ("pt-br", "Portugais (Brésil)"), ("nl", "Néerlandais"), ("ar", "Arabe"),
        ("ru", "Russe"), ("ja", "Japonais"), ("ko", "Coréen"), ("zh-cn", "Chinois"),
    ];

    public static string LanguageName(string code) =>
        OnlineLanguages.FirstOrDefault(l => l.Code == code.ToLowerInvariant()).Name ?? code.ToUpperInvariant();

    /// Change la langue des sous-titres cherchés en ligne pour ce titre (gardée pour les épisodes suivants).
    UIElement LanguagePicker()
    {
        var current = s.OnlineSubtitleLanguage;
        var menu = new MenuFlyout();
        foreach (var (code, name) in OnlineLanguages)
        {
            var item = new ToggleMenuFlyoutItem { Text = name, IsChecked = code == current };
            item.Click += (_, _) => s.SearchSubtitles(code);
            menu.Items.Add(item);
        }
        var pick = new DropDownButton
        {
            Content = K.Text(LanguageName(current), 12, FontWeights.SemiBold), Flyout = menu,
            Background = Theme.White(0), BorderThickness = new Thickness(0), Padding = new Thickness(6, 2, 6, 2),
        };
        var label = K.Text("Langue", 12, color: Theme.Secondary);
        label.VerticalAlignment = VerticalAlignment.Center;
        return K.H(6, label, pick).Pad(10, 6, 10, 0)
            .Tip("Change la langue des sous-titres cherchés en ligne pour ce titre (gardée pour les épisodes suivants).");
    }

    UIElement Online()
    {
        var body = OnlineBody();
        return m.OnlineSubs is OnlineSubs.Searching ? body : K.V(0, LanguagePicker(), body);
    }

    UIElement OnlineBody()
    {
        switch (m.OnlineSubs)
        {
            case OnlineSubs.Searching:
                return K.H(6, K.Spinner(14), K.Text("Recherche du meilleur sous-titre…", 12)).Pad(10, 10);
            case OnlineSubs.Message msg:
                return K.V(2, Small(msg.Text).Pad(10, 6, 10, 0), K.Link("Réessayer", s.SearchSubtitles).Pad(10, 0, 10, 0));
            case OnlineSubs.Embedded e:
                return K.V(2, Small($"Sous-titres de la vidéo choisis ({e.Label}) : déjà calés, rien à télécharger.").Pad(10, 6, 10, 0),
                           K.Link("Chercher quand même en ligne", s.SearchSubtitlesOnline).Pad(10, 0, 10, 0));
            case OnlineSubs.Results r:
                var v = new StackPanel { Spacing = 2 };
                v.Children.Add(K.Caps("En ligne", 10, Theme.Secondary).Pad(10, 8, 10, 0));
                foreach (var x in r.List)
                    v.Children.Add(Row(OnlineLabel(x), x.Id == m.LoadedOnlineSub, () => s.PickOnlineSubtitle(x.Id)).Tip(OnlineHelp(x)));
                if (OpenSubtitlesAccount.Shared.RemainingText is { } left) v.Children.Add(Small(left).Pad(10, 0, 10, 0));
                return v;
            default:
                return K.Link("Sous-titres en ligne", s.SearchSubtitles).Pad(10, 4, 10, 0);
        }
    }

    /// « FR · Ce fichier · Film.2024.1080p… · SME ».
    static string OnlineLabel(SubtitleResult r)
    {
        var parts = new List<string> { r.Language.ToUpperInvariant() };
        if (r.HashMatch) parts.Add("Ce fichier");
        parts.Add(r.Release);
        if (r.HearingImpaired) parts.Add("SME");
        if (r.MachineTranslated) parts.Add("traduction auto");
        return string.Join(" · ", parts);
    }

    static string OnlineHelp(SubtitleResult r)
    {
        var parts = new List<string> { r.Release, $"{r.Downloads} téléchargements" };
        if (r.HashMatch) parts.Add("envoyé pour exactement ce fichier");
        if (r.Fps is { } f) parts.Add($"fait pour {f.ToString("0.000", System.Globalization.CultureInfo.GetCultureInfo("fr-FR"))} i/s");
        return string.Join(" — ", parts);
    }

    static Button Row(string label, bool selected, Action action)
    {
        var content = K.H(8,
            Icons.Make(Icons.Check, 11).Hidden(false),
            K.Text(label, 13, selected ? FontWeights.SemiBold : FontWeights.Normal, lines: 1));
        ((FontIcon)content.Children[0]).Opacity = selected ? 1 : 0;
        var box = K.Box(content, selected ? Theme.White(0.1) : null, 7, new Thickness(10, 7, 10, 7));
        var b = K.Plain(box, action);
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        b.HorizontalContentAlignment = HorizontalAlignment.Left;
        return b;
    }
}

/// La carte de fin d'épisode, en bas à droite, façon Apple TV.
sealed class NextEpisodeCard : UserControl
{
    public NextEpisodeCard(PlayerSession s, NextCard card)
    {
        if (card.Compact && card.Kind == NextCard.KindOf.Ready)
        {
            Content = K.GlassCapsule(K.H(8, K.Text("Épisode suivant", 13, FontWeights.SemiBold), Icons.Make(Icons.Next, 11)), s.PlayNextNow,
                                     new Thickness(16, 9, 16, 9)).Tip(card.Title);
            return;
        }
        var heading = card.SecondsLeft is { } n ? $"ÉPISODE SUIVANT DANS {n} S" : "ÉPISODE SUIVANT";
        var subtitle = card.Kind == NextCard.KindOf.Missing ? $"{card.Label} · pas dans ta bibliothèque" : card.Label;
        var picture = K.Box(Img.Remote(TMDbClient.ImageUrl(card.Still ?? card.Backdrop, "w780"), decodeWidth: 304),
                            Theme.Brush(Windows.UI.Color.FromArgb(255, 41, 41, 41)), 9).Size(152, 86);
        var text = K.V(4, K.Caps(heading, 10), K.Text(card.Title, 15, FontWeights.Bold, lines: 2), K.Text(subtitle, 11, FontWeights.Medium, Theme.White(0.65)));
        text.VerticalAlignment = VerticalAlignment.Center;
        var top = K.Columns("Auto,*", picture, text);
        top.ColumnSpacing = 14;

        var actions = new Grid();
        var leftAction = card.Kind == NextCard.KindOf.Ready
            ? CardButton(K.Label("Lire maintenant", Icons.Play, 12, color: Theme.Black(1)), s.PlayNextNow, primary: true, fill: card.Fraction)
            : (UIElement)new MissingEpisodeAction(card.TmdbId, card.Episode);
        var right = K.H(8);
        if (card.SceneAfter is { } target) right.Children.Add(CardButton(K.Text("Passer le générique", 12, FontWeights.SemiBold), () => s.SeekTo(target)));
        right.Children.Add(CardButton(K.Text(card.Ended ? "Fermer" : "Regarder le générique", 12, FontWeights.SemiBold), s.DismissNext));
        right.HorizontalAlignment = HorizontalAlignment.Right;
        ((FrameworkElement)leftAction).HorizontalAlignment = HorizontalAlignment.Left;
        actions.Children.Add(leftAction);
        actions.Children.Add(right);

        var box = K.Box(K.V(12, top, actions), Theme.Brush(Windows.UI.Color.FromArgb(0xD8, 0x18, 0x16, 0x1A)), 16, new Thickness(14), Theme.White(0.14));
        box.Width = card.SceneAfter == null ? 410 : 520;
        Content = box;
    }

    /// Bouton de la carte ; le compte à rebours remplit le bouton principal.
    public static Button CardButton(UIElement label, Action action, bool primary = false, double? fill = null)
    {
        var grid = new Grid();
        if (primary)
        {
            grid.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Fill = Theme.White(fill == null ? 1 : 0.62) });
            if (fill is { } f)
            {
                var bar = new Microsoft.UI.Xaml.Shapes.Rectangle { Fill = Theme.White(1), HorizontalAlignment = HorizontalAlignment.Left };
                grid.SizeChanged += (_, e) => bar.Width = e.NewSize.Width * f;
                grid.Children.Add(bar);
            }
        }
        else
        {
            grid.Background = Theme.White(0.14);
        }
        if (label is FrameworkElement fe) { fe.Margin = new Thickness(14, 8, 14, 8); fe.HorizontalAlignment = HorizontalAlignment.Center; }
        if (primary && label is TextBlock t) t.Foreground = Theme.Black(1);
        grid.Children.Add(label);
        var b = K.Plain(new Border { Child = grid, CornerRadius = new CornerRadius(100) }, action);
        b.CornerRadius = new CornerRadius(100);
        b.AllowFocusOnInteraction = false;
        return b;
    }
}

/// Épisode suivant absent : Télécharger, sa progression, ou pourquoi on ne peut pas. Ne lance jamais rien tout seul.
sealed class MissingEpisodeAction : UserControl
{
    public MissingEpisodeAction(int tmdbId, EpisodeKey key)
    {
        var series = SeriesModel.Of(tmdbId);
        Content = new Reactive(() => Build(series, key), Reactive.On(series), Reactive.On(DownloadsModel.Shared), Reactive.On(TrackerModel.Shared));
        // l'indexeur n'est interrogé qu'au moment où la carte paraît
        Loaded += (_, _) => series.Show(key.Season, key.Episode);
    }

    static UIElement Build(SeriesModel series, EpisodeKey key)
    {
        var tracker = TrackerModel.Shared;
        if (tracker.GrabErrors.TryGetValue(series.Key, out var err)) return Note("Échec du téléchargement").Tip(err);
        var snap = series.Snap(key.Season);
        switch (snap.Statuses.GetValueOrDefault(key.Episode) ?? new EpisodeStatus.Unknown())
        {
            case EpisodeStatus.Available:
                return series.Recommended(key.Episode, snap) != null
                    ? NextEpisodeCard.CardButton(K.Label("Télécharger", Icons.Download, 12, color: Theme.Black(1)),
                                                 () => series.DownloadEpisode(key.Season, key.Episode), primary: true).Tip("Télécharger l'épisode suivant")
                    : Note("Version à choisir sur sa fiche");
            case EpisodeStatus.InSeasonPack:
                return snap.Plan.OfferPack
                    ? NextEpisodeCard.CardButton(K.Label("Télécharger la saison", Icons.Download, 12, color: Theme.Black(1)),
                                                 () => series.DownloadSeason(key.Season), primary: true)
                    : Note("Seulement en saison complète");
            case EpisodeStatus.Downloading d:
                return K.H(8, new ProgressRing { IsIndeterminate = d.Phase != DownloadPhase.Downloading, Value = d.Progress * 100, Width = 28, Height = 28 },
                           Note(d.Phase == DownloadPhase.Downloading ? $"{(int)(d.Progress * 100)} %" : d.Phase.Label()));
            case EpisodeStatus.Sending: return Note("Envoi…");
            case EpisodeStatus.Arriving or EpisodeStatus.Owned: return Note("Ajout à la bibliothèque…");
            case EpisodeStatus.Unavailable: return Note("Rien sur l'indexeur");
            case EpisodeStatus.Upcoming: return Note("Pas encore diffusé");
            default:
                if (!tracker.Configured) return Note("Indexeur non branché");
                if (series.ReleaseErrors.ContainsKey(key.Season)) return Note("Indexeur injoignable");
                return K.Spinner();
        }
    }

    static TextBlock Note(string text) => K.Text(text, 12, FontWeights.SemiBold, Theme.White(0.8), lines: 1);
}

/// Panneau « Épisodes » du lecteur : toute la saison par-dessus la vidéo (qui continue derrière), avec image, numéro,
/// titre, durée, résumé, progression et disponibilité de chaque épisode. Clic : lire tout de suite s'il est là ;
/// un épisode seulement téléchargeable a son bouton « Télécharger » explicite.
sealed class EpisodesPanel : UserControl
{
    readonly PlayerSession s;
    readonly SeriesModel series;
    readonly EpisodeKey? current;
    int? season;

    public EpisodesPanel(PlayerSession session, SeriesModel series, EpisodeKey? current)
    {
        s = session;
        this.series = series;
        this.current = current;
        Width = 520;
        Content = new Reactive(Build, Reactive.On(series), Reactive.On(DownloadsModel.Shared), Reactive.On(TrackerModel.Shared));
    }

    List<int> Seasons
    {
        get
        {
            var owned = series.Files.Select(f => f.Season).OfType<int>().ToHashSet();
            var list = series.TmdbSeasons.Union(owned).Where(x => x > 0).Order().ToList();
            return list.Count == 0 ? owned.Order().ToList() : list;
        }
    }

    int Shown => season ?? current?.Season ?? Seasons.FirstOrDefault(1);

    UIElement Build()
    {
        var shown = Shown;
        series.Show(shown);
        var snap = series.Snap(shown);
        var header = new Grid { Margin = new Thickness(22, 54, 22, 14) };
        var titles = K.V(2, K.Text(series.Media?.Title ?? "Épisodes", 13, FontWeights.SemiBold, Theme.Secondary), K.Text("Épisodes", 24, FontWeights.Bold));
        UIElement picker;
        var seasons = Seasons;
        if (seasons.Count > 1)
        {
            var combo = new ComboBox { ItemsSource = seasons.Select(x => $"Saison {x}").ToList(), SelectedIndex = Math.Max(0, seasons.IndexOf(shown)) };
            combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) { season = seasons[combo.SelectedIndex]; ((Reactive)Content).Rebuild(); } };
            picker = combo;
        }
        else picker = K.Text($"Saison {shown}", 14, FontWeights.SemiBold, Theme.Secondary);
        var right = K.H(12, picker, K.GlassCircle(Icons.Close, 30, s.ToggleEpisodes, 12).Tip("Fermer (Échap)"));
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.VerticalAlignment = VerticalAlignment.Bottom;
        header.Children.Add(titles);
        header.Children.Add(right);

        var list = new StackPanel { Spacing = 6, Margin = new Thickness(18, 0, 18, 24) };
        FrameworkElement? currentRow = null;
        foreach (var n in snap.Numbers)
        {
            var row = Row(shown, n, snap);
            if (current == new EpisodeKey(shown, n)) currentRow = row;
            list.Children.Add(row);
        }
        if (snap.Numbers.Count == 0)
        {
            if (series.LoadingEpisodes.Contains(shown))
                for (var i = 0; i < 4; i++) list.Children.Add(K.Box(null, Theme.White(0.06), 10).Size(h: 96));
            else
                list.Children.Add(K.Text("Aucun épisode connu pour cette saison.", color: Theme.Secondary).Pad(20, 20));
        }
        var scroll = new ScrollViewer { Content = list };
        // l'épisode en cours est visible dès l'ouverture
        if (currentRow != null) currentRow.Loaded += (_, _) => currentRow.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5, AnimationDesired = false });
        var grid = new Grid { Background = Theme.Brush(Windows.UI.Color.FromArgb(0xE6, 0x16, 0x14, 0x18)) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(scroll, 1);
        grid.Children.Add(header);
        grid.Children.Add(scroll);
        return grid;
    }

    FrameworkElement Row(int shown, int n, SeriesModel.Snapshot snap)
    {
        var info = series.Info(shown, n);
        var file = snap.Files.GetValueOrDefault(n);
        var status = snap.Statuses.GetValueOrDefault(n) ?? new EpisodeStatus.Unknown();
        var isCurrent = current == new EpisodeKey(shown, n);
        var stream = SeriesStreams.Of(series.TmdbId).Episode(shown, n);
        var key = new TitleKey(MediaKind.Tv, series.TmdbId, new EpisodeKey(shown, n));
        var point = Watch.Point(key);

        var pic = new Grid { Background = Theme.Brush(Windows.UI.Color.FromArgb(255, 41, 41, 41)), Width = 150, Height = 84 };
        if ((info?.StillPath ?? file?.StillPath) is { } still) pic.Children.Add(Img.Remote(TMDbClient.ImageUrl(still, "w300"), decodeWidth: 300));
        if (point is { InProgress: true })
        {
            var bar = new Grid { Height = 3, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6) };
            bar.Children.Add(K.Box(null, Theme.White(0.25), 2));
            bar.Children.Add(K.Box(null, Theme.AccentBrush, 2).Size(w: 138 * point.Fraction).Align(HorizontalAlignment.Left, VerticalAlignment.Stretch));
            pic.Children.Add(bar);
        }
        if (isCurrent)
            pic.Children.Add(K.Box(K.Label("En cours", Icons.Play, 9, FontWeights.ExtraBold), Theme.AccentBrush, 100, new Thickness(6, 3, 6, 3))
                .Align(HorizontalAlignment.Left, VerticalAlignment.Top).Pad(6, 6, 0, 0));
        var picture = K.Box(pic, null, 8);

        var title = K.Columns("*,Auto",
            K.Text($"{n}. {EpisodeText.Title(info, file, n)}", 14, FontWeights.SemiBold, lines: 1),
            Format.Minutes(info?.Runtime) is { } mins ? K.Text(mins, 11, color: Theme.Secondary) : null);
        var text = K.V(4, title);
        if (info?.Overview is { Length: > 0 } o) text.Children.Add(K.Text(o, 12, color: Theme.Secondary, lines: 3));
        if (file == null && stream != null)
        {
            var watched = point?.Watched == true;
            text.Children.Add(K.Label(watched ? "Vu · streaming" : point?.InProgress == true ? "Reprendre en streaming" : "En streaming",
                                      watched ? Icons.Check : Icons.Tv, 11, color: watched ? Theme.Secondary : Theme.White(1)));
        }
        else text.Children.Add(StateLine(status, file));

        var content = K.Columns("Auto,*", picture, text);
        content.ColumnSpacing = 14;
        var box = K.Box(content, isCurrent ? Theme.White(0.12) : null, 12, new Thickness(10), isCurrent ? new SolidColorBrush(Theme.AccentText) { Opacity = 0.7 } : null);
        var button = K.Plain(box, () =>
        {
            if (file != null) { if (!isCurrent) s.PlayEpisode(file); else s.ToggleEpisodes(); }
            else if (stream != null) { if (!isCurrent) s.PlayStreamEpisode(new EpisodeKey(shown, n)); else s.ToggleEpisodes(); }
            // un épisode seulement téléchargeable ne se lance pas d'un clic sur la ligne : bouton « Télécharger » explicite
        });
        button.AllowFocusOnInteraction = false;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;   // toute la largeur du panneau, même texte court
        var downloadable = file == null && stream == null && status is EpisodeStatus.Available;
        // téléchargeable : la ligne reste nette (son bouton agit), un clic dessus ne fait rien
        button.IsEnabled = file != null || stream != null || downloadable;
        // clic droit : lire depuis une source précise
        var titleText = series.Media?.Title ?? "";
        var sources = Sources.Now(key, [titleText], series.Media?.Year);
        if (sources.Count > 0)
        {
            var menu = new MenuFlyout();
            menu.Items.Add(new MenuFlyoutItem { Text = "Lire depuis", IsEnabled = false });
            foreach (var opt in sources)
            {
                var item = new MenuFlyoutItem { Text = opt.Label, Icon = new FontIcon { Glyph = opt.IsFile ? Icons.Film : Icons.Tv, FontFamily = Icons.Font } };
                item.Click += (_, _) => { s.ToggleEpisodes(); Sources.Play(opt, key, titleText); };
                menu.Items.Add(item);
            }
            button.ContextFlyout = menu;
        }
        if (!downloadable) return button;
        var dl = K.Plain(K.Box(K.Label("Télécharger", Icons.Download, 11, FontWeights.SemiBold, Theme.AccentTextBrush), Theme.White(0.14), 100,
                               new Thickness(10, 5, 10, 5)), () => series.DownloadEpisode(shown, n)).Tip("Télécharger la meilleure version de cet épisode");
        dl.AllowFocusOnInteraction = false;
        dl.HorizontalAlignment = HorizontalAlignment.Right;
        dl.VerticalAlignment = VerticalAlignment.Bottom;
        dl.Margin = new Thickness(10);
        var g = new Grid();
        g.Children.Add(button);
        g.Children.Add(dl);
        return g;
    }

    UIElement StateLine(EpisodeStatus status, MediaFile? file)
    {
        var tracker = TrackerModel.Shared;
        (string Text, string Glyph, Brush Color) l = status switch
        {
            EpisodeStatus.Owned when file?.Watched == true => ("Vu", Icons.Check, Theme.Secondary),
            EpisodeStatus.Owned when file?.InProgress == true => ("Reprendre", Icons.Play, Theme.White(1)),
            EpisodeStatus.Owned => ("Lire", Icons.Play, Theme.White(1)),
            EpisodeStatus.Sending => ("Envoi…", Icons.Download, Theme.AccentTextBrush),
            EpisodeStatus.Downloading d => ($"{d.Phase.Label()} · {(int)(d.Progress * 100)} %", Icons.Download, Theme.AccentTextBrush),
            EpisodeStatus.Arriving => ("Arrive dans la bibliothèque…", Icons.Download, Theme.AccentTextBrush),
            EpisodeStatus.Available a => ($"{a.Count} version{(a.Count > 1 ? "s" : "")} à télécharger", Icons.Download, Theme.Secondary),
            EpisodeStatus.InSeasonPack => ("Seulement en saison complète", Icons.Box, Theme.Secondary),
            EpisodeStatus.Upcoming => ("Pas encore diffusé", Icons.Calendar, Theme.Secondary),
            EpisodeStatus.Unavailable => (tracker.Configured ? "Rien sur l'indexeur" : "Pas dans la bibliothèque", Icons.Minus, Theme.Secondary),
            _ => (tracker.Configured ? "Recherche des versions…" : "Pas dans la bibliothèque", Icons.More, Theme.Secondary),
        };
        return K.Label(l.Text, l.Glyph, 11, FontWeights.SemiBold, l.Color);
    }
}
