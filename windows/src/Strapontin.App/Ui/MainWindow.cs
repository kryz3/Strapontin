using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

namespace Strapontin.App.Ui;

/// La fenêtre de la bibliothèque (ContentView.swift) : la barre d'onglets en capsule qui flotte sur les images,
/// la page de l'onglet, et les pages ouvertes par-dessus (fiches, grilles…), avec retour arrière.
sealed class MainWindow : Window
{
    readonly Grid root = new();
    readonly Grid pages = new();
    readonly Grid bar;
    readonly Button back;
    FrameworkElement? tabPage;
    readonly List<(string Route, FrameworkElement Page)> pushed = [];
    TopTab shownTab = (TopTab)(-1);

    public MainWindow()
    {
        Title = "Strapontin";
        var nav = Nav.Shared;
        root.Background = Theme.Backdrop();
        root.RequestedTheme = ElementTheme.Dark;
        root.Children.Add(pages);
        root.Children.Add(TopScrim());

        back = KCards.CircleButton(Icons.ChevronLeft, () => nav.Back(), "Retour (Échap)", 34);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.VerticalAlignment = VerticalAlignment.Top;
        back.Margin = new Thickness(14, 10, 0, 0);
        root.Children.Add(back);

        bar = TopBar();
        root.Children.Add(bar);
        root.Children.Add(StatusPill());
        Content = root;

        // l'image va jusqu'en haut de la fenêtre, sous les boutons de la barre de titre
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(40, 255, 255, 255);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Strapontin.ico"));
        if (AppWindow.Presenter is OverlappedPresenter p) { p.PreferredMinimumWidth = 760; p.PreferredMinimumHeight = 560; }
        // la capsule et le bouton retour restent cliquables dans la zone de la barre de titre
        root.SizeChanged += (_, _) => Passthrough();
        bar.SizeChanged += (_, _) => Passthrough();
        back.SizeChanged += (_, _) => Passthrough();
        back.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Passthrough());

        root.Watch(nav, Show, nameof(Nav.Tab), nameof(Nav.Stack));
        Keys();
        Drop();
        Activated += (_, _) => Passthrough();
    }

    // MARK: pages

    void Show()
    {
        var nav = Nav.Shared;
        if (nav.Tab != shownTab || tabPage == null)
        {
            shownTab = nav.Tab;
            foreach (var (_, page) in pushed) pages.Children.Remove(page);
            pushed.Clear();
            if (tabPage != null) pages.Children.Remove(tabPage);
            tabPage = TabPage(nav.Tab);
            pages.Children.Insert(0, tabPage);
        }
        // pile : on garde les pages communes, on retire ce qui a été dépilé, on empile le reste
        var keep = 0;
        while (keep < pushed.Count && keep < nav.Stack.Count && pushed[keep].Route == nav.Stack[keep]) keep++;
        for (var i = pushed.Count - 1; i >= keep; i--) { pages.Children.Remove(pushed[i].Page); pushed.RemoveAt(i); }
        for (var i = keep; i < nav.Stack.Count; i++)
        {
            var page = Route(nav.Stack[i]);
            pushed.Add((nav.Stack[i], page));
            pages.Children.Add(page);
        }
        // seule la page du dessus est visible ; celles du dessous gardent leur défilement pour le retour
        tabPage.Visibility = pushed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < pushed.Count; i++) pushed[i].Page.Visibility = i == pushed.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
        back.Visibility = pushed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Essai.Enabled) Essai.Say($"page {(pushed.Count > 0 ? pushed[^1].Route : nav.Tab.Title())}");
    }

    static FrameworkElement TabPage(TopTab t) => t switch
    {
        TopTab.Search => Pages.Search(),
        TopTab.Home => Pages.Home(),
        TopTab.Movies => Pages.Category(MediaKind.Movie),
        TopTab.Shows => Pages.Category(MediaKind.Tv),
        TopTab.ForYou => Pages.ForYou(),
        TopTab.Live => Pages.Live(),
        TopTab.MyList => Pages.MyList(),
        _ => Pages.Downloading(),
    };

    /// Les pages par leur nom, comme `navigationDestination` sur Mac.
    public static FrameworkElement Route(string id)
    {
        FrameworkElement page;
        if (id.StartsWith("all:", StringComparison.Ordinal)) page = Pages.Library(id == "all:tv" ? MediaKind.Tv : MediaKind.Movie);
        else if (GenreLink.Parse(id) is { } g) page = Pages.Genre(g.Kind, g.Id);
        else if (EpisodeLink.Parse(id) is { } ep) page = Pages.Episode(ep.TmdbId, ep.Season, ep.Episode);
        // une seule page par fiche : aperçu tant qu'on ne l'a pas, fiche de la bibliothèque dès qu'elle arrive
        else if ((TMDbLink.Parse(id) ?? TMDbLink.ParseKey(id)) is { } t) page = Pages.Fiche(t.Kind, t.Id);
        else if (PersonLink.Parse(id) is { } pid) page = Pages.Person(pid);
        else if (id.StartsWith("dl:", StringComparison.Ordinal)) page = DownloadDetailPage.Make(id);
        else if (id == "tracker") page = Pages.Tracker();
        else if (id.StartsWith("livegroup:", StringComparison.Ordinal)) page = Pages.LiveGroup(id[10..]);
        else if (id.StartsWith("vod:", StringComparison.Ordinal)) page = Pages.VodDetail(id[4..]);
        else if (id == "history") page = Pages.History();
        else if (id == "storage") page = Pages.Storage();
        else if (id == "settings" || id.StartsWith("settings:", StringComparison.Ordinal)) page = Pages.Settings(id.Length > 9 ? id[9..] : null);
        else page = Pages.Detail(id);
        // les pages empilées ont leur propre fond (on ne voit pas celle du dessous)
        if (page is Control c && c.Background == null) c.Background = Theme.Backdrop();
        else if (page is Panel p && p.Background == null) p.Background = Theme.Backdrop();
        return page;
    }

    // MARK: barre du haut

    /// Voile sombre sous la barre : onglets et boutons restent lisibles sur une image claire.
    static FrameworkElement TopScrim() => new Microsoft.UI.Xaml.Shapes.Rectangle
    {
        Height = 120, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
        Fill = new LinearGradientBrush
        {
            StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(178, 0, 0, 0), Offset = 0 },
                new GradientStop { Color = Color.FromArgb(89, 0, 0, 0), Offset = 0.5 },
                new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 1 },
            },
        },
    };

    /// La barre du haut, façon tvOS : loupe, onglets, réglages, dans une pastille translucide.
    static Grid TopBar()
    {
        var nav = Nav.Shared;
        var items = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var capsule = new Border
        {
            Child = items, Padding = new Thickness(3), CornerRadius = new CornerRadius(100),
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x2A, 0x26, 0x28)), BorderBrush = Theme.White(0.12), BorderThickness = new Thickness(0.5),
            Shadow = new ThemeShadow(), Translation = new System.Numerics.Vector3(0, 0, 24),
        }.Capsule();
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 0, 0) };
        host.Children.Add(capsule);

        // la liste des téléchargements change à chaque relevé de Transmission : reconstruire la barre à chaque fois
        // retirait la roue dentée et fermait son menu avant qu'on ait pu cliquer un élément
        string? shown = null;
        void Build()
        {
            var key = $"{nav.Tab}|{IPTVStore.Shared.Configured}|{DownloadsModel.Shared.VisibleEntries().Count(e => !e.IsDone)}";
            if (key == shown) return;
            shown = key;
            items.Children.Clear();
            items.Children.Add(TabButton(TopTab.Search, null, Icons.Search, "Recherche (Ctrl+F)"));
            // façon Netflix : l'accueil, la découverte, les films, les séries, sa liste ; le direct à part
            foreach (var t in new[] { TopTab.Home, TopTab.ForYou, TopTab.Movies, TopTab.Shows, TopTab.MyList }) items.Children.Add(TabButton(t, null));
            // IPTV : seulement quand une playlist est configurée
            if (IPTVStore.Shared.Configured) items.Children.Add(TabButton(TopTab.Live, null));
            var downloading = DownloadsModel.Shared.VisibleEntries().Count(e => !e.IsDone);
            if (downloading > 0) items.Children.Add(TabButton(TopTab.Downloads, downloading));
            items.Children.Add(Gear());
        }
        host.Watch(nav, Build, nameof(Nav.Tab));
        host.Watch(IPTVStore.Shared, Build, false, nameof(IPTVStore.Configured));
        host.Watch(DownloadsModel.Shared, () =>
        {
            Build();
            if (nav.Tab == TopTab.Downloads && !DownloadsModel.Shared.VisibleEntries().Any(e => !e.IsDone)) nav.Select(TopTab.Home);
        }, false, nameof(DownloadsModel.Entries));
        return host;
    }

    static Button TabButton(TopTab t, int? count, string? glyph = null, string? tip = null)
    {
        var selected = Nav.Shared.Tab == t;
        var fg = selected ? Theme.Black(1) : Theme.White(0.85);
        UIElement label;
        if (glyph != null) label = Icons.Make(glyph, 13, fg);
        else
        {
            var h = K.H(5, K.Text(t.Title(), 13, selected ? FontWeights.SemiBold : FontWeights.Medium, fg));
            if (count is { } n)
                h.Children.Add(new Border
                {
                    Child = K.Text(n.ToString(), 10, FontWeights.Bold), Background = Theme.AccentBrush, CornerRadius = new CornerRadius(100),
                    Padding = new Thickness(5, 1, 5, 1), VerticalAlignment = VerticalAlignment.Center,
                }.Capsule());
            label = h;
        }
        var b = new Button
        {
            Content = label, Height = 26, MinWidth = glyph != null ? 30 : 0, Padding = new Thickness(glyph != null ? 0 : 14, 0, glyph != null ? 0 : 14, 0),
            CornerRadius = new CornerRadius(100), BorderThickness = new Thickness(0),
            Background = selected ? Theme.White(0.92) : new SolidColorBrush(Colors.Transparent),
        };
        b.Resources["ButtonBackgroundPointerOver"] = selected ? Theme.White(0.92) : Theme.White(0.12);
        b.Resources["ButtonBackgroundPressed"] = selected ? Theme.White(0.8) : Theme.White(0.2);
        b.Resources["ButtonForegroundPointerOver"] = fg;
        if (tip != null) b.Tip(tip);
        b.Click += (_, _) => Nav.Shared.Select(t);
        return b.Capsule();
    }

    /// La roue dentée : les réglages et les pages sans onglet (le menu « Aller » et « Fichier » du Mac).
    static Button Gear()
    {
        var b = new Button
        {
            Content = Icons.Make(Icons.Settings, 13, Theme.White(0.85)), Width = 30, Height = 26, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(100), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Colors.Transparent),
        };
        b.Resources["ButtonBackgroundPointerOver"] = Theme.White(0.12);
        b.Tip("Réglages et plus");
        var nav = Nav.Shared;
        b.Click += (_, _) =>
        {
            var m = new MenuFlyout();
            m.Items.Add(new MenuFlyoutItem { Text = "Réglages", KeyboardAcceleratorTextOverride = "Ctrl+," }.Also(i => i.Click += (_, _) => nav.OpenRoot("settings")));
            m.Items.Add(new MenuFlyoutSeparator());
            m.Items.Add(Accel(KCards.Item("Historique", () => nav.OpenRoot("history")), VirtualKey.Y));
            m.Items.Add(Accel(KCards.Item("Stockage", () => nav.OpenRoot("storage")), VirtualKey.S, true));
            if (TrackerModel.Shared.Configured) m.Items.Add(Accel(KCards.Item("Recherche de téléchargements", () => nav.OpenRoot("tracker")), VirtualKey.I, true));
            m.Items.Add(new MenuFlyoutSeparator());
            m.Items.Add(Accel(KCards.Item("Rescanner la bibliothèque", () => LibraryStore.Shared.Rescan(true)), VirtualKey.R));
            m.Items.Add(Accel(KCards.Item("Télécharger un fichier .torrent…", () => Commands.ImportTorrent(b.XamlRoot)), VirtualKey.O));
            m.Items.Add(Accel(KCards.Item("Télécharger depuis un lien…", () => _ = Commands.MagnetDialog(b.XamlRoot)), VirtualKey.O, true));
            m.Items.Add(new MenuFlyoutSeparator());
            m.Items.Add(KCards.Item("Assistant de démarrage…", () => nav.GoTo("welcome")));
            if (AppUpdater.Available) m.Items.Add(KCards.Item("Rechercher les mises à jour…", () => _ = AppUpdater.Shared.CheckForUpdates(true)));
            m.ShowAt(b);
        };
        return b.Capsule();
    }

    /// Le raccourci affiché à droite de l'élément de menu (il est géré par la fenêtre).
    static MenuFlyoutItem Accel(MenuFlyoutItem i, VirtualKey key, bool shift = false)
    {
        i.KeyboardAcceleratorTextOverride = "Ctrl+" + (shift ? "Maj+" : "") + (char)key;
        return i;
    }

    /// Le passage de la souris dans la zone de la barre de titre : la capsule et le bouton retour restent cliquables.
    void Passthrough()
    {
        if (root.XamlRoot == null) return;
        var scale = root.XamlRoot.RasterizationScale;
        var rects = new List<Windows.Graphics.RectInt32>();
        foreach (var e in new FrameworkElement[] { bar, back })
        {
            if (e.Visibility != Visibility.Visible || e.ActualWidth == 0) continue;
            var pt = e.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
            rects.Add(new((int)(pt.X * scale), (int)(pt.Y * scale), (int)(e.ActualWidth * scale), (int)(e.ActualHeight * scale)));
        }
        try { InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray()); }
        catch (Exception) { }
    }

    // MARK: messages du bas

    /// Ce que la bibliothèque fait (scan, fiches) et sa dernière erreur, en pilule au bas de la fenêtre.
    static FrameworkElement StatusPill()
    {
        var store = LibraryStore.Shared;
        var r = new Reactive(() =>
        {
            var v = K.V(8);
            if (store.LastError is { } e)
            {
                var h = K.H(10, Icons.Make(Icons.Warning, 13, new SolidColorBrush(Color.FromArgb(255, 0xFF, 0x9F, 0x0A))),
                    K.Text(e, 12, FontWeights.Medium, lines: 2).Size(w: double.NaN).Align(HorizontalAlignment.Left, VerticalAlignment.Center));
                if (e.Contains("TMDb", StringComparison.Ordinal)) h.Children.Add(K.Link("Réglages", () => Nav.Shared.OpenRoot("settings:metadata")));
                var close = K.Plain(Icons.Make(Icons.Close, 10, Theme.Secondary), () => store.LastError = null).Tip("Fermer");
                close.Padding = new Thickness(4);
                h.Children.Add(close);
                v.Children.Add(Pill(h));
            }
            if (store.Status.Length > 0) v.Children.Add(Pill(K.H(8, K.Spinner(14), K.Text(store.Status, 12, FontWeights.Medium, lines: 1))));
            return v.Children.Count == 0 ? null : v;
        }, Reactive.On(store, nameof(LibraryStore.Status), nameof(LibraryStore.LastError)))
        { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 18) };
        return r;
    }

    static Border Pill(UIElement content) => new Border
    {
        Child = content, Padding = new Thickness(16, 9, 16, 9), MaxWidth = 720,
        Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x2A, 0x26, 0x28)), BorderBrush = Theme.White(0.1), BorderThickness = new Thickness(0.5),
        HorizontalAlignment = HorizontalAlignment.Center,
    }.Capsule();

    // MARK: clavier, souris, glisser-déposer

    void Keys()
    {
        var nav = Nav.Shared;
        void Add(VirtualKey key, VirtualKeyModifiers mods, Action a)
        {
            var k = new KeyboardAccelerator { Key = key, Modifiers = mods };
            k.Invoked += (_, e) => { e.Handled = true; a(); };
            root.KeyboardAccelerators.Add(k);
        }
        var ctrl = VirtualKeyModifiers.Control;
        var ctrlShift = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;
        // menu « Aller » du Mac
        Add(VirtualKey.Number1, ctrl, () => nav.Select(TopTab.Home));
        Add(VirtualKey.Number2, ctrl, () => nav.Select(TopTab.ForYou));
        Add(VirtualKey.Number3, ctrl, () => nav.Select(TopTab.Movies));
        Add(VirtualKey.Number4, ctrl, () => nav.Select(TopTab.Shows));
        Add(VirtualKey.Number5, ctrl, () => nav.Select(TopTab.MyList));
        Add(VirtualKey.Number6, ctrl, () => { if (IPTVStore.Shared.Configured) nav.Select(TopTab.Live); });
        Add(VirtualKey.F, ctrl, () => nav.Select(TopTab.Search));
        Add(VirtualKey.Y, ctrl, () => nav.OpenRoot("history"));
        Add(VirtualKey.S, ctrlShift, () => nav.OpenRoot("storage"));
        Add(VirtualKey.I, ctrlShift, () => nav.OpenRoot("tracker"));
        Add((VirtualKey)0xBC, ctrl, () => nav.OpenRoot("settings"));   // Ctrl+, comme sur Mac
        Add(VirtualKey.R, ctrl, () => LibraryStore.Shared.Rescan(true));
        Add(VirtualKey.O, ctrl, () => Commands.ImportTorrent(root.XamlRoot));
        Add(VirtualKey.O, ctrlShift, () => _ = Commands.MagnetDialog(root.XamlRoot));
        // retour arrière comme dans l'Explorateur ou un navigateur : Alt+←, Échap hors saisie, bouton « précédent » de la souris
        Add(VirtualKey.Left, VirtualKeyModifiers.Menu, () => nav.Back());
        root.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || e.Handled) return;
            if (FocusManager.GetFocusedElement(root.XamlRoot) is TextBox or AutoSuggestBox or PasswordBox) return;
            e.Handled = nav.Back();
        };
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            var p = e.GetCurrentPoint(root).Properties;
            if (p.IsXButton1Pressed) e.Handled = nav.Back();
        }), true);
    }

    /// .torrent ou magnet déposé sur la fenêtre : il apparaît dans la bibliothèque, avec sa fiche si on la trouve.
    void Drop()
    {
        root.AllowDrop = true;
        root.DragOver += (_, e) =>
        {
            var v = e.DataView;
            if (v.Contains(StandardDataFormats.StorageItems) || v.Contains(StandardDataFormats.Text) || v.Contains(StandardDataFormats.WebLink))
                e.AcceptedOperation = DataPackageOperation.Copy;
        };
        root.Drop += async (_, e) =>
        {
            var v = e.DataView;
            var dropped = new List<string>();
            try
            {
                if (v.Contains(StandardDataFormats.StorageItems))
                    foreach (var i in await v.GetStorageItemsAsync()) dropped.Add(i.Path);
                if (v.Contains(StandardDataFormats.WebLink)) dropped.Add((await v.GetWebLinkAsync()).ToString());
                else if (v.Contains(StandardDataFormats.Text)) dropped.AddRange((await v.GetTextAsync()).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            }
            catch (Exception) { }
            Commands.Add(dropped);
        };
    }
}
