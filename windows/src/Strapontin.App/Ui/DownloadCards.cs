using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace Strapontin.App.Ui;

/// Téléchargements dans la bibliothèque : affiches avec la progression, rangée « En téléchargement »,
/// panneau de suivi sur les fiches, page d'un téléchargement non identifié (DownloadCards.swift).
static class PhaseLook
{
    public static Color Tint(this DownloadPhase p) => p switch
    {
        DownloadPhase.Error => Color.FromArgb(255, 0xFF, 0x45, 0x3A),
        DownloadPhase.Paused => KCards.Gray(0.6),
        DownloadPhase.Waiting or DownloadPhase.Queued => Color.FromArgb(255, 0xFF, 0x9F, 0x0A),
        DownloadPhase.Done => Color.FromArgb(255, 0x30, 0xD1, 0x58),
        _ => Theme.Accent,
    };

    public static string Icon(this DownloadPhase p) => p switch
    {
        DownloadPhase.Downloading => Icons.Download,
        DownloadPhase.Waiting => Icons.Antenna,
        DownloadPhase.Metadata or DownloadPhase.Checking => Icons.History,
        DownloadPhase.Queued => Icons.History,
        DownloadPhase.Paused => Icons.Pause,
        DownloadPhase.Error => Icons.Warning,
        _ => Icons.Check,
    };

    /// Pastille sur l'affiche (rien quand ça télécharge normalement : l'anneau suffit).
    public static string? BadgeText(this DownloadPhase p) => p switch
    {
        DownloadPhase.Paused => "EN PAUSE",
        DownloadPhase.Waiting => "EN ATTENTE",
        DownloadPhase.Queued => "EN FILE",
        DownloadPhase.Error => "ERREUR",
        DownloadPhase.Checking => "VÉRIFICATION",
        DownloadPhase.Metadata => "PRÉPARATION",
        DownloadPhase.Done => "TERMINÉ",
        _ => null,
    };
}

static partial class KCards
{
    /// Anneau de progression façon Apple (téléchargement d'une app), avec l'icône d'état au centre.
    public static Grid ProgressRing(double progress, DownloadPhase phase, double size = 34)
    {
        var tint = new SolidColorBrush(phase.Tint());
        var g = new Grid { Width = size, Height = size, IsHitTestVisible = false };
        g.Children.Add(new Ellipse { Fill = Theme.Black(0.55) });
        g.Children.Add(new Ellipse { Stroke = Theme.White(0.22), StrokeThickness = 3, Margin = new Thickness(3) });
        var p = Math.Clamp(progress, 0.02, 1);
        var c = size / 2;
        var r = c - 4.5;
        if (p >= 0.999) g.Children.Add(new Ellipse { Stroke = tint, StrokeThickness = 3, Margin = new Thickness(3) });
        else
        {
            var a = p * 2 * Math.PI;
            var fig = new PathFigure { StartPoint = new Point(c, c - r), IsClosed = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = new Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), Size = new Size(r, r),
                IsLargeArc = p > 0.5, SweepDirection = SweepDirection.Clockwise,
            });
            g.Children.Add(new Path
            {
                Stroke = tint, StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Data = new PathGeometry { Figures = { fig } },
            });
        }
        g.Children.Add(Icons.Make(phase.Icon(), size * 0.32, tint).Align(HorizontalAlignment.Center, VerticalAlignment.Center));
        return g;
    }

    /// Barre fine en bas de l'affiche, comme la progression de lecture.
    public static Grid DownloadStrip(double progress, DownloadPhase phase) =>
        Strip(progress, phase == DownloadPhase.Downloading ? Theme.White(1) : new SolidColorBrush(phase.Tint()));

    /// Progression posée sur une affiche (série qui télécharge une nouvelle saison, film qu'on retélécharge…).
    /// Isolée : seules ces vignettes suivent le moteur toutes les 2 s.
    public static FrameworkElement DownloadOverlay(string mediaKey)
    {
        var r = new Reactive(() =>
        {
            if (DownloadsModel.Shared.Entry(mediaKey) is not { IsDone: false } e) return null;
            var g = new Grid { IsHitTestVisible = false };
            g.Children.Add(DownloadStrip(e.Progress, e.Phase));
            var ring = ProgressRing(e.Progress, e.Phase, 30);
            ring.Margin = new Thickness(8);
            ring.HorizontalAlignment = HorizontalAlignment.Right;
            ring.VerticalAlignment = VerticalAlignment.Top;
            g.Children.Add(ring);
            ToolTipService.SetToolTip(g, (e.SeasonLabel.Length == 0 ? "" : e.SeasonLabel + " · ") + e.StatusLine());
            return g;
        }, Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries)));
        r.IsHitTestVisible = false;
        return r;
    }

    /// Affiche d'un téléchargement : celle de la fiche, ou une affiche générique (nom du torrent) s'il n'est pas identifié.
    public static FrameworkElement DownloadPosterCard(DownloadEntry entry, double? width = 168)
    {
        var art = new Grid { Background = PosterFill(0.22, 0.1) };
        if (entry.Media is { PosterPath: not null } m)
            art.Children.Add(Images.View(LibraryStore.Shared.Media.ContainsKey(m.Key) ? Images.Poster(m) : TMDbClient.ImageUrl(m.PosterPath, "w342"), decodeWidth: 342));
        else art.Children.Add(GenericPoster(entry.Title, entry.Kind, entry.Year?.ToString()));
        // en pause ou en erreur : l'affiche pâlit
        if (entry.Phase is DownloadPhase.Paused or DownloadPhase.Error) art.Opacity = 0.55;
        var sheen = Sheen();
        var box = new AspectBox(1.5, art, BottomShade(0.5, 0.6), sheen) { CornerRadius = new CornerRadius(Theme.Corner) };
        if (!entry.IsDone) box.Children.Add(DownloadStrip(entry.Progress, entry.Phase));
        var ring = ProgressRing(entry.Progress, entry.Phase);
        ring.Margin = new Thickness(8);
        ring.HorizontalAlignment = HorizontalAlignment.Right;
        ring.VerticalAlignment = VerticalAlignment.Top;
        box.Children.Add(ring);
        // empilées : à côté de l'anneau, deux pastilles ne tiennent pas sur la largeur d'une affiche
        var badges = K.V(4,
            entry.Phase.BadgeText() is { } b ? Badge(b, entry.Phase == DownloadPhase.Error ? Red : Theme.Black(0.65)) : null,
            entry.IsIdentified ? null : Badge("NON IDENTIFIÉ", Red));
        badges.Margin = new Thickness(8);
        badges.HorizontalAlignment = HorizontalAlignment.Left;
        badges.VerticalAlignment = VerticalAlignment.Top;
        box.Children.Add(badges);

        var line = string.Join(" · ", new[] { entry.SeasonLabel, entry.StatusLine() }.Where(s => s.Length > 0));
        var caption = K.V(2, K.Text(entry.Title, 13, FontWeights.SemiBold, lines: 1),
            K.Text(line, 11, null, entry.Phase == DownloadPhase.Error ? new SolidColorBrush(DownloadPhase.Error.Tint()) : Theme.Secondary, lines: 1));
        caption.Opacity = 0.85;
        var card = Card(K.V(9, box, caption), () => Nav.Shared.Open(entry.MediaKey ?? entry.Id));
        if (width is { } w) card.Width = w;
        card.Tip(string.Join("\n", entry.Torrents.Select(t => t.Name)));
        Motion.HoverScale(card, box, 1.06f, h => { sheen.Opacity = h ? 1 : 0; caption.Opacity = h ? 1 : 0.85; });
        card.Menu(() => DownloadMenu(card, entry));
        return card;
    }

    /// Menu commun (affiche, fiche).
    public static MenuFlyout DownloadMenu(FrameworkElement anchor, DownloadEntry entry)
    {
        var d = DownloadsModel.Shared;
        var m = new MenuFlyout();
        var active = entry.Current.Where(t => !t.IsDone).Select(t => t.Hash).ToList();
        if (active.Count > 0)
        {
            if (entry.Phase == DownloadPhase.Paused) m.Items.Add(Item("Reprendre", () => d.Resume(active)));
            else m.Items.Add(Item("Mettre en pause", () => d.Pause(active)));
        }
        if (entry.Phase == DownloadPhase.Error) m.Items.Add(Item("Réessayer", () => d.Resume(active.Count == 0 ? entry.Hashes : active)));
        m.Items.Add(Item(entry.IsIdentified ? "Changer de fiche…" : "Rattacher à une fiche…", () => _ = AttachDialog.Show(anchor.XamlRoot, entry)));
        if (entry.Torrents.FirstOrDefault() is { ContentPath.Length: > 0 } t) m.Items.Add(Item("Afficher dans l'Explorateur", () => Shell.Reveal(t.ContentPath)));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item(entry.IsDone ? "Retirer des téléchargements…" : "Annuler le téléchargement…",
            () => _ = Shell.ConfirmCancelDownload(anchor.XamlRoot, entry), true));
        return m;
    }

    /// Rangée « En téléchargement », en tête de l'accueil, des films et des séries.
    public static FrameworkElement DownloadingShelf(MediaKind? kind = null, double top = 0) => new Reactive(() =>
    {
        var list = DownloadsModel.Shared.VisibleEntries(kind);
        if (list.Count == 0) return null;
        var s = Shelf("En téléchargement", list.Select(e => (UIElement)DownloadPosterCard(e)));
        s.Margin = new Thickness(0, top, 0, 0);
        return s;
    }, Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries)), Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items)));

    /// Bloc « Téléchargement » d'une fiche : chaque torrent avec sa progression, pause / reprise / annuler.
    /// `showFinished` faux : un torrent fini qui partage encore n'a rien à dire. `only` : les torrents d'un épisode.
    public static FrameworkElement DownloadPanel(string entryId, bool showFinished = true, IReadOnlySet<string>? only = null) => new Reactive(() =>
    {
        var d = DownloadsModel.Shared;
        if (d.EntryById(entryId) is not { } e || (!showFinished && e.IsDone)) return null;
        var head = K.H(12, K.Text(e.IsDone ? "Téléchargé" : "Téléchargement", 21, FontWeights.Bold),
            !e.IsDone && only == null ? K.Text(e.StatusLine(), 14, FontWeights.Medium, Theme.Secondary).Align(HorizontalAlignment.Left, VerticalAlignment.Bottom) : null);
        var rows = K.V(2);
        foreach (var t in e.Torrents.Where(t => (showFinished || !t.IsDone) && (only?.Contains(t.Hash) ?? true)))
            rows.Children.Add(TorrentRow(t, e));
        var v = K.V(12, head, rows);
        if (d.Error is { } err) v.Children.Add(K.Label(err, Icons.Warning, 13, FontWeights.Normal, new SolidColorBrush(DownloadPhase.Waiting.Tint())));
        v.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 0);
        return v;
    }, Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries), nameof(DownloadsModel.Error)), Reactive.On(ContentCheck.Shared));

    static FrameworkElement TorrentRow(Torrent t, DownloadEntry e)
    {
        var d = DownloadsModel.Shared;
        var phase = t.Phase();
        var name = K.H(6);
        if (e.Kind == MediaKind.Tv && EpisodeTransfer.Make(t, d.Book[t.Hash]) is { } x) name.Children.Add(SpecBadge(TransferBadge(x)));
        name.Children.Add(K.Text(t.Name, 12, null, Theme.Secondary, lines: 2));
        var bar = new ProgressBar { Value = t.Progress * 100, Maximum = 100, Foreground = new SolidColorBrush(phase.Tint()), MinHeight = 4 };
        var info = K.Text(Line(t, phase), 11, null, phase == DownloadPhase.Error ? new SolidColorBrush(DownloadPhase.Error.Tint()) : Theme.Secondary);
        var buttons = K.H(10);
        if (!t.IsDone)
            buttons.Children.Add(CircleButton(phase == DownloadPhase.Paused ? Icons.Play : Icons.Pause,
                () => { if (phase == DownloadPhase.Paused) d.Resume([t.Hash]); else d.Pause([t.Hash]); },
                phase == DownloadPhase.Paused ? "Reprendre" : "Mettre en pause"));
        Button? cancel = null;
        cancel = CircleButton(Icons.Close, () => _ = Shell.ConfirmCancelDownload(cancel!.XamlRoot, Single(e, t), [t.Hash]),
            t.IsDone ? "Retirer des téléchargements" : "Annuler le téléchargement");
        buttons.Children.Add(cancel);
        var row = K.Columns("Auto,*,Auto", ProgressRing(t.Progress, phase, 30), K.V(6, name, bar, info, ContentLine(t, e)).Pad(14, 0, 16, 0), buttons);
        return K.Box(row, Theme.White(0.04), 10, new Thickness(14, 10, 14, 10));
    }

    /// Ce que contient vraiment le fichier, lu dans son en-tête ; alerte si la langue voulue n'y est pas.
    static UIElement? ContentLine(Torrent t, DownloadEntry e)
    {
        var check = ContentCheck.Shared;
        if (check.Tracks.GetValueOrDefault(t.Hash.ToLowerInvariant()) is { } m)
        {
            var lacks = check.LacksWantedLanguage(t.Hash);
            var color = lacks ? FicheUi.Orange : Theme.White(1);
            var line = K.H(6, Icons.Make(lacks ? Icons.Warning : Icons.Check, 12, lacks ? FicheUi.Orange : FicheUi.Green),
                           K.Text(m.Summary, 12, FontWeights.Medium, color, wrap: true));
            if (lacks && !t.IsDone)
            {
                HyperlinkButton? link = null;
                link = K.Link("Annuler et choisir une autre version", () => _ = Shell.ConfirmCancelDownload(link!.XamlRoot, Single(e, t), [t.Hash]), 12);
                line.Children.Add(link);
            }
            var tip = (m.File is { } f ? $"Lu dans « {f} »" : "")
                      + (lacks ? $"\nNi son ni sous-titres complets en {MediaTracks.LanguageName(ContentCheck.WantedLanguage)} dans ce fichier." : "");
            if (tip.Trim().Length > 0) line.Tip(tip.Trim());
            return line;
        }
        if (!t.IsDone && TorrentEngine.Shared.Current == TorrentEngine.Backend.Builtin)
            return K.Text("Son et sous-titres : lecture du début du fichier…", 11, null, Theme.Secondary);
        return null;
    }

    static string TransferBadge(EpisodeTransfer x)
    {
        if (x.Episodes is not { } r) return $"SAISON {x.Season}";
        var first = $"S{x.Season:00}E{r.Lo:00}";
        return r.Hi > r.Lo ? first + $"–E{r.Hi:00}" : first;
    }

    static DownloadEntry Single(DownloadEntry e, Torrent t) => e with { Torrents = [t], Current = [t], Phase = t.Phase() };

    static string Line(Torrent t, DownloadPhase phase)
    {
        var pct = $"{(int)Math.Floor(t.Progress * 100)} %";
        var parts = new List<string> { phase == DownloadPhase.Done ? "Terminé" : phase.Label() };
        if (phase != DownloadPhase.Done) parts.Add(pct);
        parts.Add(Format.Size(t.Size));
        if (phase == DownloadPhase.Downloading && t.Dlspeed > 0) { parts.Add($"{Format.Size(t.Dlspeed)}/s"); parts.Add(Format.Eta(t.Eta)); }
        return string.Join(" · ", parts.Where(p => p.Length > 0));
    }
}

/// Page d'un téléchargement qu'on n'a pas su rattacher à une fiche (ou ouvert depuis son affiche générique).
static class DownloadDetailPage
{
    public static FrameworkElement Make(string entryId)
    {
        var page = new Reactive(() =>
        {
            var d = DownloadsModel.Shared;
            if (d.EntryById(entryId) is { } e)
            {
                var poster = new AspectBox(1.5, new Grid { Background = KCards.PosterFill(0.22, 0.1), Children = { KCards.GenericPoster(e.Title, e.Kind, e.Year?.ToString()) } })
                    { Width = 200, CornerRadius = new CornerRadius(Theme.Corner) };
                var ring = KCards.ProgressRing(e.Progress, e.Phase);
                ring.Margin = new Thickness(8);
                ring.HorizontalAlignment = HorizontalAlignment.Right;
                ring.VerticalAlignment = VerticalAlignment.Top;
                poster.Children.Add(ring);
                var buttons = K.H(12);
                Button? attach = null;
                attach = KCards.PlayPill("Rattacher à une fiche", () => _ = AttachDialog.Show(attach!.XamlRoot, e), Icons.Link);
                buttons.Children.Add(attach);
                if (e.Torrents.FirstOrDefault() is { ContentPath.Length: > 0 } t)
                    buttons.Children.Add(KCards.CircleButton(Icons.Folder, () => Shell.Reveal(t.ContentPath), "Afficher dans l'Explorateur"));
                buttons.Margin = new Thickness(0, 6, 0, 0);
                var text = K.V(12, K.Text(e.Title, 40, FontWeights.Black, lines: 2),
                    K.Text("Strapontin n'a pas trouvé la fiche de ce téléchargement. Rattache-le pour avoir l'affiche, le résumé, puis « Lire » dans la bibliothèque.",
                           14, null, Theme.Secondary, wrap: true).Size(520), buttons);
                text.VerticalAlignment = VerticalAlignment.Bottom;
                var top = K.Columns("Auto,*", poster, text.Pad(32, 0, 0, 0)).Pad(Theme.Margin, 90, Theme.Margin, 0);
                return Pages.Scroll(K.V(36, top, KCards.DownloadPanel(entryId)).Pad(0, 0, 0, 60));
            }
            // rattaché à une fiche : la page devient cette fiche (pas de page morte dans la pile)
            if (d.Book[entryId.StartsWith("dl:", StringComparison.Ordinal) ? entryId[3..] : entryId]?.MediaKey is { } key
                && TMDbLink.ParseKey(key) is { } k)
                return Pages.Fiche(k.Kind, k.Id);
            // annulé : on revient en arrière
            UiThread.Post(() => Nav.Shared.Back());
            return null;
        }, Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries)));
        return page;
    }
}

/// Choisir la fiche TMDb d'un téléchargement (recherche par titre, pré-remplie avec ce que le nom laisse deviner).
static class AttachDialog
{
    public static async Task Show(XamlRoot? root, DownloadEntry entry)
    {
        root ??= Shell.MainRoot;
        if (root == null) return;
        var guess = TorrentGuess.Parse(entry.Torrents.FirstOrDefault()?.Name ?? "");
        var link = DownloadsModel.Shared.Book[entry.Torrents.FirstOrDefault()?.Hash ?? ""];
        var query = new TextBox { PlaceholderText = "Titre", Text = entry.Media?.Title ?? guess?.Title ?? entry.Title, MinWidth = 300 };
        var kind = new ComboBox { Items = { "Film", "Série" }, SelectedIndex = entry.Kind == MediaKind.Tv ? 1 : 0 };
        var season = new TextBox { Width = 60, Text = (link?.Season ?? guess?.Season)?.ToString() ?? "" };
        var episode = new TextBox { Width = 70, PlaceholderText = "toute", Text = (link?.Episode ?? guess?.Episode)?.ToString() ?? "" };
        var tvRow = K.H(8, K.Text("Saison").Align(HorizontalAlignment.Left, VerticalAlignment.Center), season,
            K.Text("Épisode").Align(HorizontalAlignment.Left, VerticalAlignment.Center), episode,
            K.Text("Épisode vide : la saison entière.", 11, null, Theme.Secondary).Align(HorizontalAlignment.Left, VerticalAlignment.Center));
        var grid = new FlowGrid { Min = 110, Max = 130, Spacing = 16, RowSpacing = 16 };
        var spinner = K.Spinner(24).Hidden(true);
        ContentDialog? dialog = null;
        MediaKind Kind() => kind.SelectedIndex == 1 ? MediaKind.Tv : MediaKind.Movie;
        void UpdateKind() => tvRow.Visibility = Kind() == MediaKind.Tv ? Visibility.Visible : Visibility.Collapsed;

        // saison et épisode saisis : pour un seul torrent ; une carte qui en regroupe plusieurs garde les leurs
        void Attach(TMDbSearchResult r)
        {
            var one = r.Kind == MediaKind.Tv && entry.Hashes.Count == 1;
            foreach (var h in entry.Hashes)
                DownloadsModel.Shared.Assign(h, r.Kind, r.Id, one && int.TryParse(season.Text, out var s) ? s : null,
                    one && int.TryParse(episode.Text, out var ep) ? ep : null);
            dialog?.Hide();
        }

        var version = 0;
        async Task Search()
        {
            var c = ForYouModel.Shared.Client();
            if (c == null || query.Text.Trim().Length < 2) return;
            var v = ++version;
            spinner.Visibility = Visibility.Visible;
            var found = await Try(() => c.Search(Kind(), query.Text.Trim(), null));
            await UiThread.Switch();
            if (v != version) return;
            spinner.Visibility = Visibility.Collapsed;
            grid.Children.Clear();
            foreach (var r in found)
            {
                var pic = new AspectBox(1.5, new Grid { Background = new SolidColorBrush(KCards.Gray(0.15)) },
                    Images.View(TMDbClient.ImageUrl(r.PosterPath, "w185"))) { CornerRadius = new CornerRadius(8) };
                grid.Children.Add(KCards.Card(K.V(5, pic, K.Text(r.Title, 12, FontWeights.SemiBold, lines: 1),
                    K.Text(r.Year?.ToString() ?? "", 11, null, Theme.Secondary)), () => Attach(r)));
            }
        }

        var find = new Button { Content = "Chercher", Style = Shell.AccentStyle() };
        find.Click += (_, _) => _ = Search();
        query.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; _ = Search(); } };
        kind.SelectionChanged += (_, _) => UpdateKind();
        UpdateKind();
        var content = K.V(14,
            K.Text(entry.Torrents.FirstOrDefault()?.Name ?? entry.Title, 12, null, Theme.Secondary, lines: 2),
            K.Columns("*,Auto,Auto", query, kind.Pad(8, 0, 8, 0), find),
            tvRow,
            new ScrollViewer { Content = K.V(10, grid, spinner), Height = 340, Padding = new Thickness(0, 0, 12, 0) });
        content.Width = 600;
        dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Rattacher à une fiche", Content = content, CloseButtonText = "Annuler",
            RequestedTheme = ElementTheme.Dark,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 700.0;
        dialog.Opened += (_, _) => _ = Search();
        await Shell.Show(dialog);
    }

    static async Task<List<TMDbSearchResult>> Try(Func<Task<List<TMDbSearchResult>>> f)
    {
        try { return await f(); } catch (Exception) { return []; }
    }
}
