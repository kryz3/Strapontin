using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Strapontin.App.Ui;

/// Filtres de « Tous les films » / « Toutes les séries ».
enum LibraryFilter { All, InProgress, Unwatched, Unmatched, Downloading }
enum SortOrder { Added, Played, Title, Year, Rating }

static class LibraryLists
{
    public static string Title(this LibraryFilter f) => f switch
    {
        LibraryFilter.All => "Tout",
        LibraryFilter.InProgress => "En cours",
        LibraryFilter.Unwatched => "Pas encore vus",
        LibraryFilter.Unmatched => "Non identifiés",
        _ => "En téléchargement",
    };

    public static bool Includes(this LibraryFilter f, LibraryItem i) => f switch
    {
        LibraryFilter.All => true,
        LibraryFilter.InProgress => i.InProgress,
        LibraryFilter.Unwatched => !i.AllWatched,
        LibraryFilter.Unmatched => i.Media == null,
        _ => DownloadsModel.Shared.Entry(i.Id) is { IsDone: false },
    };

    public static string Title(this SortOrder s) => s switch
    {
        SortOrder.Added => "Ajoutés récemment",
        SortOrder.Played => "Vus récemment",
        SortOrder.Title => "Titre",
        SortOrder.Year => "Année",
        _ => "Note",
    };

    static readonly StringComparer Natural = StringComparer.Create(Format.Fr, System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);

    public static List<LibraryItem> Sort(this SortOrder s, IEnumerable<LibraryItem> list) => s switch
    {
        SortOrder.Added => list.OrderByDescending(i => i.Added).ToList(),
        SortOrder.Played => list.OrderByDescending(i => i.LastPlayed).ToList(),
        SortOrder.Title => list.OrderBy(i => i.Title, Natural).ToList(),
        SortOrder.Year => list.OrderByDescending(i => i.Year ?? 0).ToList(),
        _ => list.OrderByDescending(i => i.Media?.Rating ?? 0).ToList(),
    };

    /// Une rangée par genre (au moins deux titres), les plus fournies d'abord.
    public static List<(string Genre, List<LibraryItem> Items)> GenreRows(IEnumerable<LibraryItem> items)
    {
        var by = new Dictionary<string, List<LibraryItem>>();
        foreach (var i in items)
            foreach (var g in i.Media?.Genres ?? [])
            {
                if (!by.TryGetValue(g, out var l)) by[g] = l = [];
                l.Add(i);
            }
        return by.Where(kv => kv.Value.Count >= 2).OrderByDescending(kv => kv.Value.Count).Select(kv => (kv.Key, kv.Value)).ToList();
    }
}

static partial class Pages
{
    /// Le défilement vertical d'une page (sa barre fine apparaît au survol, comme ailleurs dans Windows).
    public static ScrollViewer Scroll(UIElement content) => new()
    {
        Content = content, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, IsTabStop = false,
    };

    static FrameworkElement Title(string text, string? count = null) =>
        K.H(10, K.Text(text, 30, FontWeights.Bold), count == null ? null : K.Text(count, 17, FontWeights.SemiBold, Theme.Secondary).Pad(0, 10, 0, 0));

    // MARK: Accueil

    static List<LibraryItem> Featured()
    {
        var withArt = LibraryStore.Shared.Items.Where(i => i.Media?.BackdropPath != null).ToList();
        var fresh = withArt.OrderByDescending(i => i.Added).Take(4);
        var best = withArt.Where(i => !i.AllWatched).OrderByDescending(i => i.Media?.Rating ?? 0).Take(4);
        var seen = new HashSet<string>();
        return fresh.Concat(best).Where(i => seen.Add(i.Id)).ToList();
    }

    /// Façon Netflix : ce qu'on reprend, ce qu'on nous propose, sa liste, les tendances ; la bibliothèque ensuite.
    public static FrameworkElement Home()
    {
        var store = LibraryStore.Shared;
        // le haut : grand visuel (ou rien) ; la bibliothèque : rangées. Chaque bloc suit ses propres modèles,
        // le défilement ne saute pas quand une rangée arrive.
        var hero = new Reactive(() => store.Items.Count == 0 ? null : HeroCarousel(Featured()), Reactive.On(store, nameof(LibraryStore.Items)));
        var picks = new Reactive(() =>
        {
            var p = ForYouModel.Shared.Cards.Take(20).Select(c => KCards.Result(c.Kind, c.TmdbId, c.Title, c.Year, c.PosterPath)).ToList();
            return p.Count == 0 ? null : KCards.TMDbShelf("Pour toi", p);
        }, Reactive.On(ForYouModel.Shared, nameof(ForYouModel.Cards)));
        var myList = new Reactive(() =>
        {
            var l = TrackerModel.Shared.Follows.Reverse().Take(20).Select(f => KCards.Result(f.Kind, f.TmdbId, f.Title, f.Year, f.PosterPath)).ToList();
            return l.Count == 0 ? null : KCards.TMDbShelf("Ma liste", l);
        }, Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Follows)));
        var library = new Reactive(() =>
        {
            var items = store.Items;
            if (items.Count == 0) return EmptyLibrary(null, DownloadsModel.Shared.VisibleEntries().Count > 0);
            var v = K.V(42, KCards.Shelf("Ajoutés récemment dans ta bibliothèque", SortOrder.Added.Sort(items).Take(20).Select(Poster)));
            var movies = items.Where(i => i.Kind == MediaKind.Movie && !i.AllWatched).ToList();
            if (movies.Count > 0) v.Children.Add(KCards.Shelf("Films à voir", SortOrder.Rating.Sort(movies).Take(20).Select(Poster)));
            var shows = items.Where(i => i.Kind == MediaKind.Tv).ToList();
            if (shows.Count > 0) v.Children.Add(KCards.Shelf("Séries", SortOrder.Played.Sort(shows).Select(Poster)));
            var unmatched = items.Where(i => i.Media == null).ToList();
            if (unmatched.Count > 0) v.Children.Add(KCards.Shelf("À identifier", unmatched.Select(Poster)));
            return v;
        }, Reactive.On(store, nameof(LibraryStore.Items)), Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries)));

        // bibliothèque vide : les téléchargements en premier, sous la barre
        var top = new Reactive(() => store.Items.Count == 0
                ? K.V(42, KCards.DownloadingShelf(null, 90), KCards.ContinueShelf())
                : K.V(42, KCards.ContinueShelf(), KCards.DownloadingShelf()),
            Reactive.On(store, nameof(LibraryStore.Items)));

        var page = K.V(42, hero, top, picks, HomeRowsUi.PersonalRows(0, 3, true), myList, HomeRowsUi.GenreTiles(),
            HomeRowsUi.PersonalRows(3, 40), HomeRowsUi.DiscoverRows(), library);
        page.Padding = new Thickness(0, 0, 0, 50);
        var scroll = Scroll(page);
        scroll.Loaded += async (_, _) =>
        {
            await ForYouModel.Shared.LoadIfNeeded();
            HomeRowsModel.Shared.Taken = ForYouModel.Shared.Cards.Take(20).Select(c => Media.MakeKey(c.Kind, c.TmdbId)).ToHashSet();
            await HomeRowsModel.Shared.Appear();
        };
        return scroll;
    }

    static UIElement Poster(LibraryItem i) => KCards.PosterCard(i);

    /// Grand visuel plein cadre qui défile tout seul, avec logo du titre et bouton Lire.
    public static FrameworkElement HeroCarousel(IReadOnlyList<LibraryItem> items)
    {
        if (items.Count == 0) return new Grid { Height = 90 };
        var root = new Grid { Height = 560 };
        // les calques eux-mêmes (Image.Parent n'est pas fiable avant l'entrée dans l'arbre visuel)
        var layers = new List<UIElement>();
        foreach (var it in items)
        {
            var img = Images.View(Images.Backdrop(it.Media), Stretch.UniformToFill, 1920);
            var holder = new Grid { Opacity = 0, Children = { img } }.Fades(1000);
            layers.Add(holder);
            root.Children.Add(holder);
        }
        root.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            IsHitTestVisible = false,
            Fill = new LinearGradientBrush
            {
                StartPoint = new(0, 0.5), EndPoint = new(0.6, 0.5),
                GradientStops = { new GradientStop { Color = Color.FromArgb(153, 0, 0, 0), Offset = 0 }, new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 1 } },
            },
        });
        root.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            IsHitTestVisible = false,
            Fill = new LinearGradientBrush
            {
                StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0, 0x11, 0x0E, 0x10), Offset = 0.35 },
                    new GradientStop { Color = Color.FromArgb(217, 0x11, 0x0E, 0x10), Offset = 0.85 },
                    new GradientStop { Color = Theme.Background, Offset = 1 },
                },
            },
        });
        var info = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false, VerticalAlignment = VerticalAlignment.Bottom }.Fades(400);
        info.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 46);
        root.Children.Add(info);

        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, Theme.Margin, 52) };
        var index = 0;
        var hover = false;
        void Show(int i)
        {
            index = (i + items.Count) % items.Count;
            for (var k = 0; k < items.Count; k++) layers[k].Opacity = k == index ? 1 : 0;
            var item = items[index];
            var overview = item.Media?.Overview is { Length: > 0 } o ? K.Text(o, 14, null, Theme.White(0.85), lines: 3).Size(520) : null;
            if (overview != null) overview.HorizontalAlignment = HorizontalAlignment.Left;
            var buttons = K.H(12,
                KCards.PlayPill(item.InProgress ? "Reprendre" : "Lire", () => Playback.Play(item, null, item.InProgress)),
                KCards.CircleButton(Icons.Info, () => Nav.Shared.Open(item.Id), "Infos"));
            buttons.Margin = new Thickness(0, 6, 0, 0);
            info.Content = K.V(14, KCards.TitleLogo(item, 460, 150, 50), KCards.MetaLine(item), overview, buttons);
            for (var k = 0; k < dots.Children.Count; k++)
            {
                var d = (Border)dots.Children[k];
                d.Width = k == index ? 20 : 7;
                d.Background = Theme.White(k == index ? 0.95 : 0.35);
            }
        }
        if (items.Count > 1)
        {
            for (var k = 0; k < items.Count; k++)
            {
                var n = k;
                var dot = new Border { Height = 7, Width = 7, CornerRadius = new CornerRadius(3.5) };
                dot.Tapped += (_, _) => Show(n);
                dots.Children.Add(dot);
            }
            root.Children.Add(dots);
            var left = KCards.CircleButton(Icons.ChevronLeft, () => Show(index - 1), null, 44).Fades();
            var right = KCards.CircleButton(Icons.Chevron, () => Show(index + 1), null, 44).Fades();
            left.HorizontalAlignment = HorizontalAlignment.Left;
            right.HorizontalAlignment = HorizontalAlignment.Right;
            left.Margin = right.Margin = new Thickness(14, 0, 14, 0);
            left.Opacity = right.Opacity = 0;
            root.Children.Add(left);
            root.Children.Add(right);
            root.PointerEntered += (_, _) => { hover = true; left.Opacity = right.Opacity = 1; };
            root.PointerExited += (_, _) => { hover = false; left.Opacity = right.Opacity = 0; };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
            timer.Tick += (_, _) => { if (!hover) Show(index + 1); };
            root.Loaded += (_, _) => timer.Start();
            root.Unloaded += (_, _) => timer.Stop();
        }
        Show(0);
        return root;
    }

    // MARK: Films, Séries

    /// Page Films ou Séries : un grand visuel puis des rangées par genre, comme l'app TV.
    public static FrameworkElement Category(MediaKind kind)
    {
        var store = LibraryStore.Shared;
        var body = new Reactive(() =>
        {
            var items = store.Items.Where(i => i.Kind == kind).ToList();
            if (items.Count == 0)
            {
                // bibliothèque vide mais quelque chose arrive : on le montre quand même
                return K.V(40, KCards.DownloadingShelf(kind, 90), KCards.ContinueShelf(kind),
                    EmptyLibrary(kind, DownloadsModel.Shared.VisibleEntries(kind).Count > 0));
            }
            var v = K.V(40,
                HeroCarousel(items.Where(i => i.Media?.BackdropPath != null).OrderByDescending(i => i.Media?.Rating ?? 0).Take(6).ToList()),
                KCards.DownloadingShelf(kind), KCards.ContinueShelf(kind),
                KCards.Shelf("Ajoutés récemment", SortOrder.Added.Sort(items).Take(20).Select(Poster)));
            foreach (var (g, list) in LibraryLists.GenreRows(items).Take(8)) v.Children.Add(KCards.Shelf(g, list.Select(Poster)));
            var unmatched = items.Where(i => i.Media == null).ToList();
            if (unmatched.Count > 0) v.Children.Add(KCards.Shelf("À identifier", unmatched.Select(Poster)));
            var all = new Button
            {
                Content = K.Label(kind == MediaKind.Movie ? "Tous les films" : "Toutes les séries", Icons.List, 15),
                Padding = new Thickness(18, 10, 18, 10), Margin = new Thickness(Theme.Margin, 0, 0, 0), CornerRadius = new CornerRadius(8),
            };
            all.Click += (_, _) => Nav.Shared.Open($"all:{kind.Raw()}");
            v.Children.Add(all);
            return v;
        }, Reactive.On(store, nameof(LibraryStore.Items)));
        return Scroll(K.V(0, body).Pad(0, 0, 0, 50));
    }

    /// « Tous les films » / « Toutes les séries » : grille filtrable et triable, avec en tête les téléchargements qui
    /// n'ont pas encore d'entrée (en cours, non identifiés, en erreur).
    public static FrameworkElement Library(MediaKind kind)
    {
        var filter = LibraryFilter.All;
        var sort = SortOrder.Title;
        var filterBox = new ComboBox { ItemsSource = Enum.GetValues<LibraryFilter>().Select(f => f.Title()).ToList(), SelectedIndex = 0, MinWidth = 150 };
        var sortBox = new ComboBox { ItemsSource = Enum.GetValues<SortOrder>().Select(s => s.Title()).ToList(), SelectedIndex = (int)SortOrder.Title, MinWidth = 170 };
        var controls = K.H(10, filterBox, sortBox);
        Reactive? grid = null;
        grid = new Reactive(() =>
        {
            var store = LibraryStore.Shared;
            var pending = filter is LibraryFilter.All or LibraryFilter.Downloading or LibraryFilter.Unmatched
                ? DownloadsModel.Shared.VisibleEntries(kind).Where(e =>
                    (e.MediaKey is not { } k || store.Item(k) == null) && (filter != LibraryFilter.Unmatched || !e.IsIdentified)).ToList()
                : [];
            var items = sort.Sort(store.Items.Where(i => i.Kind == kind && filter.Includes(i)));
            return GridBody(kind == MediaKind.Tv ? "Toutes les séries" : "Tous les films", items, pending, controls, null);
        }, Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items)), Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries)));
        filterBox.SelectionChanged += (_, _) => { filter = (LibraryFilter)filterBox.SelectedIndex; grid.Rebuild(); };
        sortBox.SelectionChanged += (_, _) => { sort = (SortOrder)sortBox.SelectedIndex; grid.Rebuild(); };
        var scroll = Scroll(grid);
        scroll.Background = Theme.Brush(Theme.Background);
        return scroll;
    }

    /// Grille d'affiches (bibliothèque filtrée, onglet « En téléchargement ») : titre, nombre, réglages à droite.
    public static FrameworkElement Grid(string title, IReadOnlyList<LibraryItem> items, IReadOnlyList<DownloadEntry> downloads) =>
        Scroll(GridBody(title, items, downloads, null, null));

    public static FrameworkElement GridBody(string title, IReadOnlyList<LibraryItem> items, IReadOnlyList<DownloadEntry> downloads,
                                            FrameworkElement? controls, FrameworkElement? footer)
    {
        // les réglages (filtre, tri) passent d'une reconstruction à l'autre : on les détache de l'ancienne grille
        if (controls?.Parent is Panel old) old.Children.Remove(controls);
        var empty = items.Count == 0 && downloads.Count == 0;
        var head = K.Columns("*,Auto", Title(title, empty && footer != null ? null : (items.Count + downloads.Count).ToString()), controls);
        var v = K.V(24, head);
        // recherche : sans résultat dans la bibliothèque, on passe directement au catalogue (pied de page)
        if (empty && footer == null) v.Children.Add(KCards.Unavailable("Rien ici", Icons.Film).Pad(0, 80, 0, 0));
        var grid = new FlowGrid();
        foreach (var d in downloads) grid.Children.Add(KCards.DownloadPosterCard(d, null));
        foreach (var i in items) grid.Children.Add(KCards.PosterCard(i, null));
        v.Children.Add(grid);
        if (footer != null) v.Children.Add(footer);
        v.Padding = new Thickness(Theme.Margin, 96, Theme.Margin, 28);
        return v;
    }

    /// Onglet « En téléchargement » (tant qu'il y en a en cours).
    public static FrameworkElement Downloading() => new Reactive(() =>
        Scroll(GridBody("En téléchargement", [], DownloadsModel.Shared.VisibleEntries().Where(e => !e.IsDone).ToList(), null, TrackerErrorNote())),
        Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries)), Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Error)));

    /// Erreur du suivi automatique (vérification des sorties, envoi au moteur…) : sa place est avec les téléchargements,
    /// pas sur la fiche d'un titre qui n'y est pour rien.
    static FrameworkElement? TrackerErrorNote()
    {
        if (TrackerModel.Shared.Error is not { } e) return null;
        var close = K.Plain(Icons.Make(Icons.Close, 11, Theme.Secondary), () => TrackerModel.Shared.Error = null).Tip("Masquer");
        return K.H(10, FicheUi.Warning($"Téléchargements : {e}"), close);
    }

    /// Bibliothèque vide : où mettre ses films, et les raccourcis vers les réglages.
    public static FrameworkElement EmptyLibrary(MediaKind? kind, bool compact = false)
    {
        var s = AppSettings.Shared;
        var names = s.Folders.Select(f => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(f))).ToList();
        var folderNames = names.Count == 0 ? "un dossier de la bibliothèque"
            : names.Count == 1 ? $"« {names[0]} »"
            : string.Join(names.Count > 2 ? ", " : " et ", names.Select(n => $"« {n} »"));
        var icon = Icons.Make(kind == null ? Icons.Film : Icons.Tv, 60, kind == null ? Theme.AccentTextBrush : Theme.Secondary);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var title = K.Text(kind == MediaKind.Tv ? "Aucune série pour l'instant" : kind == MediaKind.Movie ? "Aucun film pour l'instant" : "Installe-toi", 24, FontWeights.Bold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        var text = K.Text($"Dépose tes films et tes séries dans {folderNames} : ils apparaissent ici tout seuls, avec leur fiche.\nTu peux aussi glisser un .torrent ou un lien magnet sur la fenêtre.",
            13, null, Theme.Secondary, wrap: true);
        text.TextAlignment = TextAlignment.Center;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.MaxWidth = 640;
        var v = K.V(14, icon, title, text);
        v.HorizontalAlignment = HorizontalAlignment.Center;
        v.Margin = new Thickness(Theme.Margin, compact ? 30 : 180, Theme.Margin, 0);
        var actions = new Reactive(() =>
        {
            if (LibraryStore.Shared.IsScanning) return K.Spinner(20).Pad(0, 6, 0, 0);
            if (kind != null) return null;
            var h = K.H(12);
            if (s.Folders.FirstOrDefault() is { } first)
                h.Children.Add(KCards.SmallPill($"Ouvrir le dossier « {System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(first))} »", Icons.Folder, true, () => Shell.Open(first)));
            h.Children.Add(KCards.SmallPill("Choisir d'autres dossiers…", Icons.Add, false, () => Nav.Shared.OpenRoot("settings:library")));
            if (!TrackerModel.Shared.Configured)
                h.Children.Add(KCards.SmallPill("Configurer les téléchargements…", Icons.Antenna, false, () => Nav.Shared.OpenRoot("settings:indexer")));
            h.HorizontalAlignment = HorizontalAlignment.Center;
            h.Margin = new Thickness(0, 8, 0, 0);
            return h;
        }, Reactive.On(LibraryStore.Shared, nameof(LibraryStore.IsScanning)));
        v.Children.Add(actions);
        return v;
    }

    // MARK: Ma liste

    /// « Ma liste » : ce qu'on veut regarder ou suivre, qu'on l'ait déjà ou non. Les nouveaux épisodes d'une série
    /// de la liste se téléchargent tout seuls quand les téléchargements sont configurés.
    public static FrameworkElement MyList() => Scroll(new Reactive(() =>
    {
        var titles = TrackerModel.Shared.Follows.Reverse().Select(f => KCards.Result(f.Kind, f.TmdbId, f.Title, f.Year, f.PosterPath)).ToList();
        var v = K.V(24, Title("Ma liste").Pad(Theme.Margin, 0, Theme.Margin, 0));
        if (titles.Count == 0)
            v.Children.Add(KCards.Unavailable("Ta liste est vide", Icons.Add,
                "Sur la fiche d'un film ou d'une série, « + » l'ajoute ici. Les nouveaux épisodes des séries de ta liste se téléchargent tout seuls quand les téléchargements sont configurés.").Pad(0, 60, 0, 0));
        else v.Children.Add(KCards.TMDbShelf("", titles, grid: true));
        v.Padding = new Thickness(0, 96, 0, 40);
        return v;
    }, Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Follows))));
}
