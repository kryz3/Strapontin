using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Strapontin.App.Ui;

/// Les briques des pages : affiches, rangées, pastilles, squelettes de chargement (Components.swift).
static partial class KCards
{
    public static readonly SolidColorBrush Red = new(Color.FromArgb(0xD9, 0xE0, 0x24, 0x24));

    /// Fond d'une affiche sans image : un léger dégradé gris.
    public static Brush PosterFill(double top = 0.2, double bottom = 0.11) => new LinearGradientBrush
    {
        StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
        GradientStops =
        {
            new GradientStop { Color = Gray(top), Offset = 0 },
            new GradientStop { Color = Gray(bottom), Offset = 1 },
        },
    };

    public static Color Gray(double v) { var b = (byte)(255 * v); return Color.FromArgb(255, b, b, b); }

    /// Voile du bas d'une vignette (le texte reste lisible).
    public static Rectangle BottomShade(double from = 0.5, double opacity = 0.75) => new()
    {
        IsHitTestVisible = false,
        Fill = new LinearGradientBrush
        {
            StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = from },
                new GradientStop { Color = Color.FromArgb((byte)(255 * opacity), 0, 0, 0), Offset = 1 },
            },
        },
    };

    /// Reflet lumineux qui balaie la vignette au survol.
    public static Rectangle Sheen()
    {
        var r = new Rectangle
        {
            IsHitTestVisible = false, Opacity = 0,
            Fill = new LinearGradientBrush
            {
                StartPoint = new(0, 0), EndPoint = new(0.5, 0.5),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(46, 255, 255, 255), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 1 },
                },
            },
        };
        return r.Fades(250);
    }

    /// Barre de progression fine (lecture, téléchargement) en bas d'une vignette.
    public static Grid Strip(double fraction, Brush? fill = null, Brush? track = null, double height = 4, double side = 10, double bottom = 10)
    {
        var g = new Grid { Height = height, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(side, 0, side, bottom), IsHitTestVisible = false };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(fraction, 0, 1), GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - Math.Clamp(fraction, 0, 1), GridUnitType.Star) });
        var t = new Border { Background = track ?? Theme.Black(0.5), CornerRadius = new CornerRadius(height / 2) };
        Grid.SetColumnSpan(t, 2);
        g.Children.Add(t);
        g.Children.Add(new Border { Background = fill ?? Theme.White(1), CornerRadius = new CornerRadius(height / 2) });
        return g;
    }

    public static Border Badge(string text, Brush? color = null) => new()
    {
        Child = K.Text(text, 9.5, FontWeights.ExtraBold),
        Background = color ?? Theme.Black(0.6), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 3, 6, 3),
        HorizontalAlignment = HorizontalAlignment.Left,
    };

    /// Petit badge technique encadré (4K, HDR, Dolby Atmos…), comme sur les fiches Apple TV.
    public static Border SpecBadge(string text) => new()
    {
        Child = K.Text(text, 10, FontWeights.Bold, Theme.White(0.85)),
        BorderBrush = Theme.White(0.6), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
        Padding = new Thickness(5, 1, 5, 2), VerticalAlignment = VerticalAlignment.Center,
    };

    /// La coche « vu » en haut à droite d'une affiche.
    public static Grid WatchedCheck(double size = 18)
    {
        var g = new Grid
        {
            Width = size + 2, Height = size + 2, Margin = new Thickness(8), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
        };
        g.Children.Add(new Ellipse { Fill = Theme.Black(0.55) });
        g.Children.Add(Icons.Make(Icons.Check, size * 0.55).Align(HorizontalAlignment.Center, VerticalAlignment.Center));
        return g;
    }

    /// Affiche sans image : icône, titre et année.
    public static StackPanel GenericPoster(string title, MediaKind kind, string? subtitle = null)
    {
        var s = K.V(10,
            Icons.Make(kind == MediaKind.Tv ? Icons.Tv : Icons.Film, 30, Theme.White(0.35)).Align(HorizontalAlignment.Center, VerticalAlignment.Center),
            Centered(K.Text(title, 14, FontWeights.SemiBold, Theme.White(0.8), lines: 4)),
            subtitle == null ? null : Centered(K.Text(subtitle, 12, null, Theme.White(0.5))));
        s.VerticalAlignment = VerticalAlignment.Center;
        s.Margin = new Thickness(14, 0, 14, 0);
        return s;
    }

    static TextBlock Centered(TextBlock t) { t.TextAlignment = TextAlignment.Center; t.HorizontalAlignment = HorizontalAlignment.Center; return t; }

    /// Une image qui remplit sa boîte, coins arrondis.
    public static Border Rounded(UIElement content, double corner = Theme.Corner) => new()
    {
        Child = content, CornerRadius = new CornerRadius(corner),
    };

    // MARK: rangées

    /// Rangée horizontale avec titre, défilement et flèches au survol (la molette d'une souris ne défile que verticalement).
    public static FrameworkElement Shelf(string title, IEnumerable<UIElement> cards, double spacing = 22)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, Padding = new Thickness(Theme.Margin, 14, Theme.Margin, 14) };
        foreach (var c in cards) row.Children.Add(c);
        var sv = new ScrollViewer
        {
            Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled,
            Margin = new Thickness(0, -14, 0, -14), IsTabStop = false,
        };
        var left = K.GlassCircle(Icons.ChevronLeft, 44, () => Step(sv, -1), 16).Fades();
        var right = K.GlassCircle(Icons.Chevron, 44, () => Step(sv, 1), 16).Fades();
        left.Margin = right.Margin = new Thickness(10, 0, 10, 0);
        left.HorizontalAlignment = HorizontalAlignment.Left;
        right.HorizontalAlignment = HorizontalAlignment.Right;
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        left.Opacity = right.Opacity = 0;
        var hover = false;
        void Arrows()
        {
            left.Opacity = hover && sv.HorizontalOffset > 1 ? 1 : 0;
            right.Opacity = hover && sv.HorizontalOffset < sv.ScrollableWidth - 1 ? 1 : 0;
            left.IsHitTestVisible = left.Opacity > 0;
            right.IsHitTestVisible = right.Opacity > 0;
        }
        sv.ViewChanged += (_, _) => Arrows();
        var area = new Grid { Children = { sv, left, right } };
        area.PointerEntered += (_, _) => { hover = true; Arrows(); };
        area.PointerExited += (_, _) => { hover = false; Arrows(); };
        var v = K.V(14, title.Length == 0 ? null : K.Text(title, 21, FontWeights.Bold).Pad(Theme.Margin, 0, Theme.Margin, 0), area);
        return v;
    }

    static void Step(ScrollViewer sv, int dir) =>
        sv.ChangeView(Math.Clamp(sv.HorizontalOffset + dir * sv.ViewportWidth * 0.8, 0, sv.ScrollableWidth), null, null);

    /// Section d'une page de résultats : titre, puis message discret (« Aucun film trouvé », erreur).
    public static FrameworkElement SectionMessage(string title, string message, string? icon = null) =>
        K.V(10, K.Text(title, 21, FontWeights.Bold),
            K.H(8, icon == null ? null : Icons.Make(icon, 12, Theme.Secondary), K.Text(message, 13, null, Theme.Secondary, wrap: true)))
        .Pad(Theme.Margin, 0, Theme.Margin, 0);

    /// Page vide (« Rien ici », « Ta liste est vide ») : grande icône, titre, explication.
    public static FrameworkElement Unavailable(string title, string icon, string? description = null)
    {
        var s = K.V(12,
            Icons.Make(icon, 44, Theme.Secondary).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
            Center(K.Text(title, 20, FontWeights.Bold)),
            description == null ? null : Center(K.Text(description, 13, null, Theme.Secondary, wrap: true)));
        s.MaxWidth = 520;
        s.HorizontalAlignment = HorizontalAlignment.Center;
        return s;
    }

    static TextBlock Center(TextBlock t) { t.TextAlignment = TextAlignment.Center; t.HorizontalAlignment = HorizontalAlignment.Center; return t; }

    // MARK: chargement : un seul composant, partout

    /// Forme fantôme qui pulse doucement pendant un chargement (grilles, rangées, fiches).
    public static Border Skeleton(double width, double height, double corner = Theme.Corner)
    {
        var b = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(corner), Background = Theme.White(0.07), IsHitTestVisible = false };
        var anim = new DoubleAnimation
        {
            From = 1, To = 0.45, Duration = TimeSpan.FromMilliseconds(900), AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(anim, b);
        Storyboard.SetTargetProperty(anim, "Opacity");
        var sb = new Storyboard { Children = { anim } };
        b.Loaded += (_, _) => sb.Begin();
        b.Unloaded += (_, _) => sb.Stop();
        AutomationName(b, "Chargement");
        return b;
    }

    static void AutomationName(UIElement e, string name) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e, name);

    /// Affiche fantôme, avec ses deux lignes de titre.
    public static StackPanel SkeletonPoster(double width = 160) =>
        K.V(8, Skeleton(width, width * 1.5), Skeleton(width * 0.75, 11, 4), Skeleton(width * 0.45, 10, 4));

    /// Rangée d'affiches fantômes, avec le vrai titre de la rangée : la page a sa forme définitive dès le départ.
    public static FrameworkElement SkeletonShelf(string title, int count = 8) =>
        Shelf(title, Enumerable.Range(0, count).Select(_ => (UIElement)SkeletonPoster())).NoHit();

    // MARK: titres et boutons

    /// Le logo du titre (TMDb), ou le titre écrit s'il n'y en a pas ou s'il ne se charge pas.
    public static FrameworkElement LogoOrTitle(string? logoPath, string title, double maxWidth = 420, double maxHeight = 140, double fontSize = 46)
    {
        var text = K.Text(title, fontSize, FontWeights.Black, lines: 2);
        text.HorizontalAlignment = HorizontalAlignment.Left;
        if (logoPath == null) return text;
        var g = new Grid { MaxWidth = maxWidth, MaxHeight = maxHeight, HorizontalAlignment = HorizontalAlignment.Left };
        text.Opacity = 0;
        var img = Images.View(TMDbClient.ImageUrl(logoPath, "w500"), Stretch.Uniform, failed: () => text.Opacity = 1);
        img.HorizontalAlignment = HorizontalAlignment.Left;
        img.VerticalAlignment = VerticalAlignment.Bottom;
        g.Children.Add(text);
        g.Children.Add(img);
        return g;
    }

    public static FrameworkElement TitleLogo(LibraryItem item, double maxWidth = 420, double maxHeight = 140, double fontSize = 46) =>
        LogoOrTitle(item.Media?.LogoPath, item.Title, maxWidth, maxHeight, fontSize);

    /// Bouton rouge en pilule, comme « Lire » sur Apple TV.
    public static Button PlayPill(string title, Action action, string? glyph = null)
    {
        var b = new Button
        {
            Content = K.H(9, Icons.Make(glyph ?? Icons.Play, 14), K.Text(title, 15, FontWeights.SemiBold)),
            Padding = new Thickness(26, 11, 26, 11), CornerRadius = new CornerRadius(100),
            Background = Theme.AccentBrush, BorderThickness = new Thickness(0), Foreground = Theme.White(1),
        };
        b.Resources["ButtonBackgroundPointerOver"] = Theme.Brush(Color.FromArgb(255, 0xC8, 0x1A, 0x38));
        b.Resources["ButtonBackgroundPressed"] = Theme.Brush(Color.FromArgb(255, 0x9A, 0x0E, 0x26));
        b.Resources["ButtonForegroundPointerOver"] = Theme.White(1);
        b.Resources["ButtonForegroundPressed"] = Theme.White(0.9);
        Motion.HoverScale(b, b, 1.04f);
        b.Click += (_, _) => action();
        return b.Capsule();
    }

    /// Bouton rond translucide (Infos, Ma liste, flèches du grand visuel).
    public static Button CircleButton(string glyph, Action action, string? tip = null, double size = 42)
    {
        var b = K.GlassCircle(glyph, size, action, 15);
        b.Background = Theme.White(0.14);
        b.BorderBrush = Theme.White(0.15);
        if (tip != null) b.Tip(tip);
        return b;
    }

    /// Pilule secondaire (« Ouvrir le dossier… »).
    public static Button SmallPill(string title, string glyph, bool filled, Action action)
    {
        var b = new Button
        {
            Content = K.H(7, Icons.Make(glyph, 12), K.Text(title, 13, FontWeights.SemiBold)),
            Padding = new Thickness(16, 9, 16, 9), CornerRadius = new CornerRadius(100),
            Background = filled ? Theme.AccentBrush : Theme.White(0.1), BorderThickness = new Thickness(0), Foreground = Theme.White(1),
        };
        b.Resources["ButtonBackgroundPointerOver"] = filled ? Theme.Brush(Color.FromArgb(255, 0xC8, 0x1A, 0x38)) : Theme.White(0.18);
        b.Resources["ButtonForegroundPointerOver"] = Theme.White(1);
        b.Click += (_, _) => action();
        return b.Capsule();
    }

    /// « Film · 2024 · Science-fiction · 2 h 46 » + badges techniques.
    public static StackPanel MetaLine(LibraryItem item)
    {
        var p = new List<string> { item.Kind == MediaKind.Tv ? "Série" : "Film" };
        if (item.Year is { } y) p.Add(y.ToString());
        if (item.Media?.Genres.FirstOrDefault() is { } g) p.Add(g);
        if (item.Kind == MediaKind.Movie && item.Media?.Runtime is { } r and > 0) p.Add(r >= 60 ? $"{r / 60} h {r % 60:00}" : $"{r} min");
        if (item.Media?.ImdbRating is { } ir) p.Add($"IMDb {ir}");
        else if (item.Media?.Rating is { } rt and > 0) p.Add($"★ {rt.ToString("0.0", Format.Fr)}");
        var line = K.H(8, K.Text(string.Join(" · ", p), 13, FontWeights.Medium, Theme.White(0.8)));
        if (item.Media?.Certification is { } c) line.Children.Add(SpecBadge(c));
        var q = item.BestQuality ?? "";
        foreach (var s in new[] { "4K", "Dolby Vision", "HDR10+", "HDR", "Atmos" }.Where(q.Contains))
            line.Children.Add(SpecBadge(s == "Atmos" ? "Dolby Atmos" : s));
        return line;
    }
}

// MARK: affiches de la bibliothèque

static partial class KCards
{
    public static string Subtitle(LibraryItem item)
    {
        var parts = new List<string>();
        if (item.Year is { } y) parts.Add(y.ToString());
        if (item.Kind == MediaKind.Tv) parts.Add($"{item.Files.Count} épisode{(item.Files.Count > 1 ? "s" : "")}");
        else if (item.Media?.Genres.FirstOrDefault() is { } g) parts.Add(g);
        return string.Join(" · ", parts);
    }

    /// L'affiche d'une entrée : celle de la fiche, ou icône et titre si elle n'est pas identifiée.
    public static Grid PosterArt(LibraryItem item)
    {
        var g = new Grid { Background = PosterFill() };
        if (item.Media is { PosterPath: not null } m) g.Children.Add(Images.View(Images.Poster(m), decodeWidth: 342));
        else g.Children.Add(GenericPoster(item.Title, item.Kind));
        return g;
    }

    /// Affiche verticale avec effet de survol (agrandissement + reflet), comme sur Apple TV.
    public static FrameworkElement PosterCard(LibraryItem item, double? width = 168)
    {
        var sheen = Sheen();
        var layers = new AspectBox(1.5, PosterArt(item), sheen) { CornerRadius = new CornerRadius(Theme.Corner) };
        if (item.InProgress && item.ResumeTarget is { Duration: > 0 } f) layers.Children.Add(Strip(f.Position / f.Duration));
        layers.Children.Add(DownloadOverlay(item.Id));
        if (item.Media is { } md) layers.Children.Add(StreamBadge(md.Kind, md.TmdbId, md.Title, md.Year, bottom: 4));
        var badges = K.H(4,
            item.Media == null ? Badge("NON IDENTIFIÉ", Red) : null,
            item.BestQuality?.StartsWith("4K", StringComparison.Ordinal) == true ? Badge("4K") : null);
        badges.Margin = new Thickness(8);
        badges.VerticalAlignment = VerticalAlignment.Top;
        badges.IsHitTestVisible = false;
        layers.Children.Add(badges);
        if (item.AllWatched) layers.Children.Add(WatchedCheck());
        layers.Shadow = new ThemeShadow();
        layers.Translation = new System.Numerics.Vector3(0, 0, 12);

        var caption = K.V(2, K.Text(item.Title, 13, FontWeights.SemiBold, lines: 1), K.Text(Subtitle(item), 11, null, Theme.Secondary, lines: 1));
        caption.Opacity = 0.85;
        var content = K.V(9, layers, caption);
        var card = Card(content, () => Nav.Shared.Open(item.Id));
        if (width is { } w) card.Width = w;
        Motion.HoverScale(card, layers, 1.06f, h => { sheen.Opacity = h ? 1 : 0; caption.Opacity = h ? 1 : 0.85; });
        card.Menu(() => ItemMenu(card, item));
        return card;
    }

    /// Menu d'une entrée de la bibliothèque (clic droit sur l'affiche, bouton « … » de la fiche).
    public static MenuFlyout ItemMenu(FrameworkElement anchor, LibraryItem item)
    {
        var m = new MenuFlyout();
        m.Items.Add(Item("Lire", () => Playback.Play(item, null, false)));
        if (item.InProgress) m.Items.Add(Item("Reprendre", () => Playback.Play(item, null, true)));
        m.Items.Add(new MenuFlyoutSeparator());
        // une série se marque par épisode ou par saison (sur sa fiche), pas en bloc
        if (item.Kind != MediaKind.Tv)
            m.Items.Add(Item(item.AllWatched ? "Marquer comme non vu" : "Marquer comme vu",
                () => LibraryStore.Shared.SetWatched(item.Files.Select(f => f.Path), !item.AllWatched)));
        if (item.Files.FirstOrDefault() is { } first) m.Items.Add(Item("Afficher dans l'Explorateur", () => Shell.Reveal(first.Path)));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item("Supprimer…", () => _ = Shell.ConfirmDelete(anchor.XamlRoot, DeleteRequest.Item(item)), true));
        if (item.Kind == MediaKind.Tv && item.Files.Any(f => f.Watched))
            m.Items.Add(Item("Supprimer les épisodes vus…", () => _ = Shell.ConfirmDelete(anchor.XamlRoot, DeleteRequest.Watched(item)), true));
        return m;
    }

    /// Pastille « dispo en streaming » sur une affiche, quand la playlist IPTV propose ce titre.
    public static FrameworkElement StreamBadge(MediaKind kind, int tmdbId, string title, int? year, double bottom = 0)
    {
        var host = new Reactive(() =>
        {
            if (IPTVStore.Shared.VodLookup.Refs.Count == 0 || IPTVVOD.Find(kind, tmdbId, [title], year).Count == 0) return null;
            var g = new Grid { Width = 22, Height = 22, Margin = new Thickness(8, 8, 8, 8 + bottom) };
            g.Children.Add(new Ellipse { Fill = Theme.Black(0.55) });
            g.Children.Add(Icons.Make(Icons.Tv, 10).Align(HorizontalAlignment.Center, VerticalAlignment.Center));
            return g.Tip("Disponible en streaming");
        }, Reactive.On(IPTVStore.Shared, nameof(IPTVStore.VodLookup)))
        { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        return host;
    }

    // MARK: « À suivre »

    /// La rangée « À suivre » : bibliothèque et streaming ensemble, une carte par titre.
    public static FrameworkElement ContinueShelf(MediaKind? kind = null)
    {
        var r = new Reactive(() =>
        {
            var entries = ContinueWatching.Entries(kind);
            return entries.Count == 0 ? null : Shelf("À suivre", entries.Select(e => (UIElement)ContinueCard(e)));
        }, Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items)), Reactive.On(IPTVStore.Shared, nameof(IPTVStore.Streams)));
        void Changed() => UiThread.Post(r.Rebuild);
        r.Loaded += (_, _) => ContinueWatching.Changed += Changed;
        r.Unloaded += (_, _) => ContinueWatching.Changed -= Changed;
        return r;
    }

    /// Une vignette d'« À suivre » : le titre, l'épisode, la progression ; un clic reprend avec la meilleure source.
    public static FrameworkElement ContinueCard(ContinueEntry entry)
    {
        var art = TitleArt.Shared;
        art.Request(entry.Key.MediaKey);
        if (entry.Key.Episode is { } ep) SeriesModel.Of(entry.Key.TmdbId).PrepareNext(ep.Season);
        string Title() => art.Media(entry.Key.MediaKey)?.Title ?? entry.Title;

        var picture = new Grid { Background = new SolidColorBrush(Gray(0.15)) };
        var img = new Image { Stretch = Stretch.UniformToFill };
        picture.Children.Add(img);
        var title = K.Text(Title(), 15, FontWeights.Bold, lines: 1);
        var play = PlayDisc();
        var labels = K.V(2, title, entry.Label == null ? null : K.Text(entry.Label, 11, FontWeights.SemiBold, Theme.White(0.8)));
        var bottomRow = K.Columns("*,Auto", labels, play);
        bottomRow.VerticalAlignment = VerticalAlignment.Bottom;
        bottomRow.Margin = new Thickness(12, 12, 12, 18);
        var sheen = Sheen();
        var box = new AspectBox(9.0 / 16, picture, BottomShade(), bottomRow, sheen) { CornerRadius = new CornerRadius(Theme.Corner) };
        if (entry.Fraction > 0) box.Children.Add(Strip(entry.Fraction, track: Theme.White(0.3), height: 3, side: 12, bottom: 7));

        void Refresh()
        {
            title.Text = Title();
            string? key = null;
            if (LibraryStore.Shared.Media.GetValueOrDefault(entry.Key.MediaKey) is { BackdropPath: not null } m) key = Images.Backdrop(m, "w780");
            else
            {
                var still = entry.Key.Episode is { } e ? SeriesModel.Of(entry.Key.TmdbId).Info(e.Season, e.Episode)?.StillPath : null;
                key = TMDbClient.ImageUrl(still ?? entry.Backdrop ?? art.Media(entry.Key.MediaKey)?.BackdropPath, "w780");
            }
            if (!Equals(img.Tag, key)) Images.Bind(img, key, 600);
        }
        box.Watch(art, Refresh);
        if (entry.Key.Episode != null) box.Watch(SeriesModel.Of(entry.Key.TmdbId), Refresh, false, nameof(SeriesModel.Episodes));

        var card = Card(box, async () =>
        {
            // pas de source pour l'instant : la fiche, qui propose de le télécharger
            if (!await Watch.PlayBest(entry.Key, Title(), entry.Year ?? art.Media(entry.Key.MediaKey)?.Year)) Nav.Shared.Open(entry.Key.MediaKey);
        });
        card.Width = 300;
        Motion.HoverScale(card, box, 1.04f, h => { sheen.Opacity = h ? 1 : 0; play.Opacity = h ? 1 : 0; play.Scale = new(h ? 1 : 0.6f, h ? 1 : 0.6f, 1); });
        card.Menu(() =>
        {
            var m = new MenuFlyout();
            m.Items.Add(Item("Voir la fiche", () => Nav.Shared.Open(entry.Key.MediaKey)));
            m.Items.Add(Item("Retirer d'« À suivre »", () => ContinueWatching.Hide(entry.Key.MediaKey)));
            m.Items.Add(Item("Marquer comme vu", () => Watch.SetWatched(entry.Key, true)));
            return m;
        });
        return card;
    }

    /// Le disque blanc « Lire » qui apparaît au survol d'une vignette.
    static Grid PlayDisc()
    {
        var g = new Grid { Width = 32, Height = 32, Opacity = 0, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
        g.Children.Add(new Ellipse { Fill = Theme.White(1) });
        g.Children.Add(Icons.Make(Icons.Play, 13, Theme.Black(1)).Align(HorizontalAlignment.Center, VerticalAlignment.Center));
        g.Fades(200);
        g.ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(200) };
        g.CenterPoint = new(16, 16, 0);
        g.Scale = new(0.6f, 0.6f, 1);
        return g;
    }
}
