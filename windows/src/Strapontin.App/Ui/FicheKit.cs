using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace Strapontin.App.Ui;

/// Une zone qui ne se reconstruit que quand sa « forme » change (l'onglet d'une fiche passe de l'aperçu à la fiche
/// de la bibliothèque…), pas à chaque petite mise à jour : le défilement et l'état de la page restent en place.
sealed class Switcher : ContentControl
{
    readonly Func<string> shape;
    readonly Func<string, UIElement?> build;
    string? current;

    public Switcher(Func<string> shape, Func<string, UIElement?> build, params (INotifyPropertyChanged Source, string[] Properties)[] sources)
    {
        this.shape = shape;
        this.build = build;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
        foreach (var (s, p) in sources) this.Watch(s, Update, false, p);
        Update();
    }

    void Update()
    {
        var s = shape();
        if (s == current) return;
        current = s;
        Content = build(s);
    }
}

/// Les briques des fiches (DetailView, SeriesView, aperçu TMDb) : grand visuel, boutons, versions, distribution.
static class FicheUi
{
    public const double HeroHeight = 620;

    /// Grand visuel plein cadre et dégradés : le bas fond dans la page, la gauche porte le texte.
    public static Grid Hero(string? backdrop, UIElement content, double height = HeroHeight)
    {
        var g = new Microsoft.UI.Xaml.Controls.Grid { Height = height };
        if (backdrop != null) g.Children.Add(Images.View(backdrop, Stretch.UniformToFill, 1920));
        else g.Children.Add(new Rectangle { Fill = Gradient(0, 0.5, 0, 1, KCards.Gray(0.2), Theme.Background) });
        g.Children.Add(new Rectangle { IsHitTestVisible = false, Fill = Gradient(0, 0.5, 0.65, 0.5, Color.FromArgb(166, 0, 0, 0), Color.FromArgb(0, 0, 0, 0)) });
        g.Children.Add(new Rectangle
        {
            IsHitTestVisible = false,
            Fill = new LinearGradientBrush
            {
                StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0, 0x11, 0x0E, 0x10), Offset = 0.3 },
                    new GradientStop { Color = Color.FromArgb(230, 0x11, 0x0E, 0x10), Offset = 0.88 },
                    new GradientStop { Color = Theme.Background, Offset = 1 },
                },
            },
        });
        if (content is FrameworkElement fe)
        {
            fe.VerticalAlignment = VerticalAlignment.Bottom;
            fe.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 40);
        }
        g.Children.Add(content);
        return g;
    }

    static LinearGradientBrush Gradient(double x0, double y0, double x1, double y1, Color a, Color b) => new()
    {
        StartPoint = new(x0, y0), EndPoint = new(x1, y1),
        GradientStops = { new GradientStop { Color = a, Offset = 0 }, new GradientStop { Color = b, Offset = 1 } },
    };

    public static TextBlock Tagline(string? t) => t is { Length: > 0 } ? K.Text(t, 14, FontWeights.Medium, Theme.White(0.7)).Also(x => x.FontStyle = Windows.UI.Text.FontStyle.Italic) : null!;

    public static TextBlock? Overview(string? o, int lines = 4)
    {
        if (o is not { Length: > 0 }) return null;
        var t = K.Text(o, 14, null, Theme.White(0.85), lines: lines);
        t.MaxWidth = 560;
        t.LineHeight = 20;
        t.HorizontalAlignment = HorizontalAlignment.Left;
        return t;
    }

    /// « Série · 2022 · Comédie · Drame » + certification et note, pour un titre qu'on n'a pas.
    public static StackPanel PreviewMeta(Media m)
    {
        var parts = new List<string> { m.Kind == MediaKind.Tv ? "Série" : "Film" };
        if (m.Year is { } y) parts.Add(y.ToString());
        parts.AddRange(m.Genres.Take(3));
        var h = K.H(8, K.Text(string.Join(" · ", parts), 14, FontWeights.Medium, Theme.White(0.75)));
        if (m.Certification is { } c) h.Children.Add(KCards.SpecBadge(c));
        var r = m.ImdbRating ?? m.Rating?.ToString("0.0", Format.Fr);
        if (r != null) h.Children.Add(K.Text($"★ {r}", 14, FontWeights.Medium, Theme.White(0.75)));
        return h;
    }

    public static StackPanel? Warning(string? text)
    {
        if (text == null) return null;
        return K.Label(text, Icons.Warning, 13, FontWeights.Normal, Orange);
    }

    public static readonly SolidColorBrush Orange = new(Color.FromArgb(255, 0xFF, 0x9F, 0x0A));
    public static readonly SolidColorBrush Green = new(Color.FromArgb(255, 0x30, 0xD1, 0x58));

    // MARK: boutons

    /// Le bouton « … » : le reste des actions dans un menu.
    public static Button More(Func<MenuFlyout> menu, string tip = "Plus")
    {
        Button? b = null;
        b = KCards.CircleButton(Icons.More, () => menu().ShowAt(b!), tip);
        return b;
    }

    /// « + » / « ✓ » : ajouter à Ma liste (sans rien télécharger d'un coup ; les nouveautés suivront).
    public static FrameworkElement MyListButton(Media media) => new Reactive(() =>
    {
        var t = TrackerModel.Shared;
        var inList = t.IsFollowed(media);
        return KCards.CircleButton(inList ? Icons.Check : Icons.Add, () =>
        {
            if (inList) t.Unfollow(media.Key); else t.Follow(media, backfill: false);
        }, inList ? "Dans Ma liste : cliquer pour retirer" : "Ajouter à Ma liste");
    }, Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Follows)));

    /// Le bouton « Lire » d'une fiche ou d'un épisode : la meilleure source d'un clic (le libellé dit laquelle), les
    /// autres dans le menu à côté. Reprise au même endroit quelle que soit la source.
    public static FrameworkElement PlaySourceButton(TitleKey key, string title, IReadOnlyList<string>? titles = null, int? year = null, bool compact = false)
    {
        var names = titles is { Count: > 0 } ? titles.Where(t => t.Length > 0).ToList() : [title];
        List<SourceOption>? all = null;
        Reactive? r = null;
        r = new Reactive(() =>
        {
            var list = all == null ? Sources.Now(key, names, year) : Sources.Arrange(all, key);   // un choix fait entre-temps pour ce titre
            if (list.Count == 0) return null;
            var best = list[0];
            var p = Watch.Point(key);
            var verb = p?.InProgress == true ? "Reprendre" : p?.Watched == true ? "Revoir" : "Lire";
            var h = K.H(compact ? 4 : 8);
            if (compact) h.Children.Add(KCards.SmallPill($"{verb} · {best.Short}", p?.Watched == true ? Icons.Undo : Icons.Play, true,
                () => Sources.Play(best, key, title)).Tip(best.Label));
            else h.Children.Add(KCards.PlayPill($"{verb} · {best.Short}", () => Sources.Play(best, key, title)).Tip(best.Label));
            if (list.Count > 1)
            {
                Button? more = null;
                more = KCards.CircleButton(Icons.Down, () =>
                {
                    var m = new MenuFlyout();
                    m.Items.Add(new MenuFlyoutItem { Text = "Lire depuis", IsEnabled = false });
                    foreach (var o in list)
                        m.Items.Add(new MenuFlyoutItem { Text = o.Label, Icon = new FontIcon { Glyph = o.IsFile ? Icons.Folder : Icons.Tv, FontFamily = Icons.Font } }
                            .Also(i => i.Click += (_, _) => { Sources.Remember(o, key, list); Sources.Play(o, key, title); }));
                    m.ShowAt(more!);
                }, $"Choisir la source ({list.Count})", compact ? 32 : 42);
                h.Children.Add(more);
            }
            return h;
        }, Reactive.On(IPTVStore.Shared, nameof(IPTVStore.VodLookup), nameof(IPTVStore.Progress)), Reactive.On(MyPrefs.Shared),
           Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items)));
        // toutes les sources (épisodes en streaming chargés à la demande), puis on redessine
        r.Loaded += async (_, _) =>
        {
            if (all != null) return;
            all = await Sources.All(key, names, year);
            await UiThread.Switch();
            r.Rebuild();
        };
        return r;
    }

    /// Pilule de progression à la place de « Télécharger » (null : pas encore de pourcentage, envoi en cours).
    /// « Catalogue en chargement… » tant que l'index des films et séries IPTV n'est pas chargé :
    /// le bouton de lecture en streaming peut encore apparaître, on le dit plutôt que de laisser un trou.
    public static FrameworkElement? CatalogLoadingPill()
    {
        var store = IPTVStore.Shared;
        if (!store.Configured || store.VodLookup.Count > 0) return null;
        return new Border
        {
            Child = K.H(8, K.Spinner(14), K.Text("Catalogue en chargement…", 13, FontWeights.Medium, Theme.White(0.75))),
            Padding = new Thickness(14, 8, 14, 8), CornerRadius = new CornerRadius(100), Background = Theme.White(0.1),
            VerticalAlignment = VerticalAlignment.Center,
        }.Capsule().Tip("Le catalogue des films et séries en streaming se charge : le bouton de lecture apparaîtra s'il y a ce titre.");
    }

    public static Border DownloadPill(double? progress, string label)
    {
        UIElement spinner = progress is { } p
            ? new ProgressRing { IsIndeterminate = false, Value = p * 100, Width = 18, Height = 18, Foreground = Theme.White(1) }
            : K.Spinner(18);
        return new Border
        {
            Child = K.H(10, spinner, K.Text(label, 15, FontWeights.SemiBold)),
            Padding = new Thickness(22, 11, 22, 11), CornerRadius = new CornerRadius(100), Background = Theme.White(0.14),
            BorderBrush = Theme.White(0.15), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
        }.Capsule();
    }

    // MARK: choix par titre

    /// « Pour ce film » / « Pour cette série » dans le menu … : langue, qualité, source, et revenir aux préférences.
    public static MenuFlyoutSubItem TitleChoiceMenu(string key, MediaKind kind)
    {
        var prefs = MyPrefs.Shared;
        var c = prefs.Choice(key);
        var sub = new MenuFlyoutSubItem { Text = kind == MediaKind.Tv ? "Pour cette série" : "Pour ce film" };

        var lang = new MenuFlyoutSubItem { Text = "Langue" };
        lang.Items.Add(Radio($"Comme mes préférences ({prefs.Mine.Language.Short()})", "lang", c?.Language == null, () => prefs.Update(key, x => x with { Language = null })));
        foreach (var l in LanguagePrefExt.All)
            lang.Items.Add(Radio(l.Label(), "lang", c?.Language == l, () => prefs.Update(key, x => x with { Language = l })));
        sub.Items.Add(lang);

        var quality = new MenuFlyoutSubItem { Text = "Qualité de téléchargement" };
        quality.Items.Add(Radio($"Comme mes préférences ({prefs.Mine.Quality.Label()})", "q", c?.Quality == null, () => prefs.Update(key, x => x with { Quality = null })));
        foreach (var q in QualityChoiceExt.All)
            quality.Items.Add(Radio(q.Label(), "q", c?.Quality == q, () => prefs.Update(key, x => x with { Quality = q })));
        sub.Items.Add(quality);

        var source = new MenuFlyoutSubItem { Text = "Source" };
        source.Items.Add(Radio("Le fichier s'il est téléchargé, sinon le streaming", "src", c?.Source == null,
            () => prefs.Update(key, x => x with { Source = null, StreamVersion = null })));
        source.Items.Add(Radio("Le streaming d'abord", "src", c?.Source == TitleChoice.SourceKind.Stream,
            () => prefs.Update(key, x => x with { Source = TitleChoice.SourceKind.Stream })));
        sub.Items.Add(source);

        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(new MenuFlyoutItem { Text = "Réinitialiser les choix pour ce titre", IsEnabled = c != null || SeriesTracks.Get(key) != null }
            .Also(i => i.Click += (_, _) => prefs.Reset(key)));
        return sub;
    }

    static RadioMenuFlyoutItem Radio(string text, string group, bool on, Action a) =>
        new RadioMenuFlyoutItem { Text = text, GroupName = group, IsChecked = on }.Also(i => i.Click += (_, _) => a());

    /// La ligne « Pour cette série : … » sous les boutons d'une fiche.
    public static FrameworkElement TitleChoiceSummary(string key, MediaKind kind) => new Reactive(() =>
    {
        if (MyPrefs.Shared.Summary(key, kind) is not { } s) return null;
        return K.H(8, K.Label(s, Icons.Filter, 12, FontWeights.Normal, Theme.Secondary),
            K.Link("Réinitialiser", () => MyPrefs.Shared.Reset(key)).Tip("Revenir à Mes préférences pour ce titre"));
    }, Reactive.On(MyPrefs.Shared));

    // MARK: distribution

    /// Photo ronde d'une personne, ou ses initiales.
    public static Grid PersonPhoto(string? path, string name, double size = 96)
    {
        var g = new Microsoft.UI.Xaml.Controls.Grid { Width = size, Height = size };
        g.Children.Add(new Ellipse { Fill = new SolidColorBrush(KCards.Gray(0.18)) });
        var initials = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => w[0]));
        g.Children.Add(K.Text(initials, size * 0.23, FontWeights.SemiBold, Theme.Secondary).Align(HorizontalAlignment.Center, VerticalAlignment.Center));
        if (TMDbClient.ImageUrl(path, size > 140 ? "h632" : "w185") is { } url)
        {
            var brush = new ImageBrush { Stretch = Stretch.UniformToFill };
            var photo = new Ellipse { Fill = brush, Opacity = 0 }.Fades(250);
            g.Children.Add(photo);
            _ = Load();
            async Task Load()
            {
                if (await Images.Load(url) is { } bmp) { brush.ImageSource = bmp; photo.Opacity = 1; }
            }
        }
        return g;
    }

    /// Rangée « Distribution » : chaque acteur ouvre sa page.
    public static FrameworkElement CastRow(IReadOnlyList<CastMember> cast) =>
        KCards.Shelf("Distribution", cast.Select(c =>
        {
            var v = K.V(8, PersonPhoto(c.ProfilePath, c.Name).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
                Center(K.Text(c.Name, 12, FontWeights.SemiBold, lines: 1)),
                c.Character is { Length: > 0 } ch ? Center(K.Text(ch, 11, null, Theme.Secondary, lines: 1)) : null);
            var card = KCards.Card(v, () => Nav.Shared.Open(PersonLink.Value(c.Id)));
            card.Width = 110;
            card.Tip($"Voir {c.Name}");
            return (UIElement)card;
        }), 20);

    static TextBlock Center(TextBlock t) { t.TextAlignment = TextAlignment.Center; t.HorizontalAlignment = HorizontalAlignment.Center; return t; }

    // MARK: versions à télécharger

    /// Une version trouvée sur l'indexeur, en mots simples : ce qu'on aura et si ça viendra vite (le nom au survol).
    public static FrameworkElement ReleaseRow(RankedRelease release, bool recommended, bool sent, Action download, string? blocked = null,
                                              bool firstOther = false)
    {
        var button = ReleaseButton(release, recommended, sent, download, blocked);
        // première des versions qui ne passent pas tes préférences : un titre les sépare des autres
        return firstOther
            ? K.V(6, K.Caps("Ne correspondent pas à tes préférences (langue inconnue ou autre, qualité)", 10, Theme.Secondary).Pad(4, 10, 0, 0), button)
            : button;
    }

    /// La source qui a donné cette version, quand il y en a plusieurs.
    static string? SourceName(RankedRelease r)
    {
        var list = TrackerModel.Shared.Indexers.Where(x => x.Enabled).ToList();
        if (list.Count < 2 || r.Item.SourceId is not { } id) return null;
        return list.FirstOrDefault(x => x.Id == id)?.Name;
    }

    static Button ReleaseButton(RankedRelease release, bool recommended, bool sent, Action download, string? blocked)
    {
        var icon = Icons.Make(sent ? Icons.Check : Icons.Download, 18, sent ? Green : Theme.White(release.Score == null ? 0.4 : 0.9));
        // le vrai nom de la version, tel que la source le donne (on sait ce qu'on prend), puis en mots simples
        // la langue, si ça viendra vite, et la source
        var title = K.H(8, recommended ? KCards.Badge("RECOMMANDÉE", Theme.AccentBrush).Also(x => x.VerticalAlignment = VerticalAlignment.Top) : null,
                        K.Text(release.Item.ReleaseName, 13, FontWeights.SemiBold, null, lines: 2));
        var n = release.Item.Seeders ?? 0;
        var seed = new Ellipse { Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Right,
            Fill = n == 0 ? new SolidColorBrush(DownloadPhase.Error.Tint()) : n < 5 ? Orange : Green };
        var row = K.Columns("Auto,*,Auto",
            new Border { Width = 30, Child = icon },
            K.V(4, title, K.Text(string.Join(" · ", new[] { Plain(release, withQuality: false), Availability(n), SourceName(release) }.OfType<string>()),
                             12, null, Theme.Secondary, lines: 2)).Pad(14, 0, 20, 0),
            K.V(3, K.Text(Format.Size(release.Item.Size), 13, FontWeights.SemiBold).Align(HorizontalAlignment.Right, VerticalAlignment.Top), seed));
        var box = K.Box(row, Theme.White(0.03), 10, new Thickness(14, 10, 14, 10));
        var b = KCards.Card(box, download);
        b.CornerRadius = new CornerRadius(10);
        b.IsEnabled = !sent && blocked == null;
        if (blocked != null && !sent) box.Opacity = 0.45;
        b.PointerEntered += (_, _) => box.Background = Theme.White(0.08);
        b.PointerExited += (_, _) => box.Background = Theme.White(0.03);
        b.Tip(blocked ?? ((release.Score == null ? "Ne correspond pas à tes préférences (langue, qualité), mais tu peux la prendre quand même.\n" : "") + release.Item.ReleaseName));
        b.Menu(() =>
        {
            var m = new MenuFlyout();
            if (!sent && blocked == null) m.Items.Add(KCards.Item("Télécharger", download));
            m.Items.Add(KCards.Item("Copier le nom complet", () =>
            {
                var p = new DataPackage();
                p.SetText(release.Item.ReleaseName);
                Clipboard.SetContent(p);
            }));
            if (release.Item.DetailsUrl is { } u) m.Items.Add(KCards.Item("Voir la page de cette version", () => Shell.Open(u)));
            return m;
        });
        return b;
    }

    /// « Full HD · Français · HDR · Saison complète » (sans la qualité : déjà dans le nom de la version).
    public static string? Plain(RankedRelease r, bool withQuality = true)
    {
        var p = new List<string>();
        if (withQuality) switch (r.Info.Resolution)
        {
            case 2160: p.Add("4K"); break;
            case 1080: p.Add("Full HD"); break;
            case 720: p.Add("HD"); break;
            case not null: p.Add("Basse qualité"); break;
        }
        switch (r.Info.Language)
        {
            case ReleaseLanguage.Multi: p.Add("Français + VO"); break;
            case ReleaseLanguage.Vff or ReleaseLanguage.French: p.Add("Français"); break;
            case ReleaseLanguage.Vfq: p.Add("Français (Québec)"); break;
            case ReleaseLanguage.Vostfr: p.Add("VO sous-titrée"); break;
            case ReleaseLanguage.Vo: p.Add("VO"); break;
            case null:
                // le nom ne dit rien de la langue : on le dit, sans deviner (les vraies pistes sont lues au téléchargement)
                p.Add(System.Text.RegularExpressions.Regex.IsMatch(r.Item.ReleaseName.ToLowerInvariant(), @"\benglish\b|\beng\b|\bvo\b") ? "VO (anglais)" : "Langue inconnue");
                break;
        }
        var q = r.Item.ReleaseName.ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"\bdv\b|dolby.?vision|\bdovi\b")) p.Add("Dolby Vision");
        else if (q.Contains("hdr")) p.Add("HDR");
        if (q.Contains("atmos")) p.Add("Atmos");
        if (r.Info.IsSeasonPack) p.Add("Saison complète");
        else if (r.Info.Episodes is { } e) p.Add(e.Hi > e.Lo ? $"Épisodes {e.Lo} à {e.Hi}" : $"Épisode {e.Lo}");
        return p.Count == 0 ? null : string.Join(" · ", p);
    }

    /// Si le téléchargement ira vite, d'après le nombre de personnes qui partagent la version.
    static string Availability(int n) => n switch
    {
        0 => "Personne ne la partage : ne se téléchargera sans doute pas",
        < 5 => $"Peu partagée ({n}) : téléchargement lent",
        < 50 => $"Partagée par {n} personnes",
        _ => $"Très partagée ({n}) : rapide",
    };

    /// Liste de versions dépliable : les premières, puis « Afficher les N versions ».
    public static StackPanel ReleaseList(IReadOnlyList<RankedRelease> versions, Media media, int first, Func<RankedRelease, string?>? blocked = null)
    {
        var list = K.V(2);
        var showAll = false;
        var toggle = K.Link("", () => { }, 13);
        void Fill()
        {
            list.Children.Clear();
            var tracker = TrackerModel.Shared;
            var i = 0;
            foreach (var r in versions.Take(showAll ? versions.Count : first))
            {
                list.Children.Add(ReleaseRow(r, i == 0 && r.Score != null, tracker.IsSent(r), () => tracker.Grab(r, media), blocked?.Invoke(r),
                                             RankedRelease.IsFirstOther(versions, i)));
                i++;
            }
            toggle.Content = showAll ? "Moins de versions" : $"Afficher les {versions.Count} versions";
        }
        toggle.Click += (_, _) => { showAll = !showAll; Fill(); };
        Fill();
        return K.V(8, list, versions.Count > first ? toggle : null);
    }

    /// Même liste de versions, en boîte de dialogue, pour les fiches de la bibliothèque (autre qualité, saisons).
    public static async Task VersionsDialog(XamlRoot? root, Media media)
    {
        root ??= Shell.MainRoot;
        if (root == null) return;
        var tracker = TrackerModel.Shared;
        var body = K.V(10, K.Spinner(20));
        var d = new ContentDialog
        {
            XamlRoot = root, Title = "Versions disponibles", CloseButtonText = "Fermer", RequestedTheme = ElementTheme.Dark,
            Content = new ScrollViewer { Content = body, Height = 440, Width = 700, Padding = new Thickness(0, 0, 14, 0) },
        };
        d.Resources["ContentDialogMaxWidth"] = 800.0;
        d.Opened += async (_, _) =>
        {
            List<RankedRelease> versions = [];
            string? error = null;
            try { versions = await tracker.Versions(media); } catch (Exception e) { error = e.Message; }
            await UiThread.Switch();
            body.Children.Clear();
            if (Warning(error ?? tracker.GrabErrors.GetValueOrDefault(media.Key)) is { } w) body.Children.Add(w);
            if (versions.Count == 0) body.Children.Add(K.Text("Aucune version à télécharger trouvée.", 13, null, Theme.Secondary));
            for (var i = 0; i < versions.Count; i++)
            {
                var r = versions[i];
                body.Children.Add(ReleaseRow(r, i == 0 && r.Score != null, tracker.IsSent(r), () => tracker.Grab(r, media),
                                             firstOther: RankedRelease.IsFirstOther(versions, i)));
            }
        };
        await Shell.Show(d);
    }

    // MARK: corriger la fiche

    public static async Task MatchDialog(XamlRoot? root, LibraryItem item)
    {
        root ??= Shell.MainRoot;
        if (root == null) return;
        var query = new TextBox { Text = item.Title, PlaceholderText = "Titre" };
        var year = new TextBox { Text = item.Year?.ToString() ?? "", PlaceholderText = "Année", Width = 80 };
        var kind = new ComboBox { Items = { "Film", "Série" }, SelectedIndex = item.Kind == MediaKind.Tv ? 1 : 0 };
        var list = new ListView { Height = 320, SelectionMode = ListViewSelectionMode.Single };
        var error = K.Text("", 12, null, new SolidColorBrush(DownloadPhase.Error.Tint()), wrap: true);
        List<TMDbSearchResult> results = [];
        var find = new Button { Content = "Chercher" };
        ContentDialog? d = null;
        MediaKind Kind() => kind.SelectedIndex == 1 ? MediaKind.Tv : MediaKind.Movie;
        async Task Search()
        {
            error.Text = "";
            var c = ForYouModel.Shared.Client();
            if (c == null) { error.Text = ForYouModel.MissingKeyMessage; return; }
            try { results = await c.Search(Kind(), query.Text.Trim(), int.TryParse(year.Text, out var y) ? y : null); }
            catch (Exception e) { results = []; await UiThread.Switch(); error.Text = e.Message; }
            await UiThread.Switch();
            list.Items.Clear();
            foreach (var r in results)
            {
                var pic = new Border { Width = 40, Height = 60, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(KCards.Gray(0.2)),
                    Child = Images.View(TMDbClient.ImageUrl(r.PosterPath, "w92")) };
                list.Items.Add(K.Columns("Auto,*", pic,
                    K.V(3, K.Text($"{r.Title} ({r.Year?.ToString() ?? "?"})", 14, FontWeights.SemiBold), K.Text(r.Overview, 11, null, Theme.Secondary, lines: 2)).Pad(12, 0, 0, 0)).Pad(0, 3, 0, 3));
            }
            if (d != null) d.IsPrimaryButtonEnabled = false;
        }
        find.Click += (_, _) => _ = Search();
        query.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; _ = Search(); } };
        year.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; _ = Search(); } };
        list.SelectionChanged += (_, _) => { if (d != null) d.IsPrimaryButtonEnabled = list.SelectedIndex >= 0; };
        d = new ContentDialog
        {
            XamlRoot = root, Title = "Corriger la fiche", RequestedTheme = ElementTheme.Dark, PrimaryButtonText = "Choisir",
            CloseButtonText = "Annuler", DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false,
            Content = K.V(12, K.Columns("*,Auto,Auto,Auto", query, year.Pad(8, 0, 0, 0), kind.Pad(8, 0, 0, 0), find.Pad(8, 0, 0, 0)), error, list).Size(580),
        };
        d.Resources["ContentDialogMaxWidth"] = 680.0;
        d.Opened += (_, _) => _ = Search();
        if (await Shell.Show(d) != ContentDialogResult.Primary || list.SelectedIndex < 0) return;
        var pick = results[list.SelectedIndex];
        await LibraryStore.Shared.Assign(item, Kind(), pick.Id, pick);
    }

    // MARK: chargement et erreurs

    /// Fiche en cours de chargement : la forme de la page (grand visuel, titre, boutons), sans sablier.
    public static FrameworkElement Skeleton() => K.V(18,
        KCards.Skeleton(double.NaN, 520, 0).Also(s => s.HorizontalAlignment = HorizontalAlignment.Stretch),
        K.V(12, KCards.Skeleton(340, 34, 6), KCards.Skeleton(260, 12, 4),
            K.H(12, KCards.Skeleton(110, 40, 20), KCards.Skeleton(40, 40, 20))).Pad(Theme.Margin, 0, Theme.Margin, 0)).NoHit();

    /// Pas de clé TMDb : ce qui manque, et où l'ajouter (au lieu d'un chargement sans fin).
    public static FrameworkElement MissingTMDbKey(bool compact = false)
    {
        var text = K.Text(ForYouModel.MissingKeyMessage + " Elle est gratuite et se colle dans Réglages › Fiches.", 13, null, Theme.Secondary, wrap: true);
        text.MaxWidth = 460;
        if (!compact) { text.TextAlignment = TextAlignment.Center; text.HorizontalAlignment = HorizontalAlignment.Center; }
        var buttons = K.H(12,
            KCards.SmallPill("Ajouter une clé", Icons.Settings, true, () => Nav.Shared.OpenRoot("settings:metadata")),
            KCards.SmallPill("Obtenir une clé gratuite", Icons.Link, false, () => Shell.Open("https://www.themoviedb.org/settings/api")));
        buttons.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        var v = K.V(12,
            compact ? null : Icons.Make(Icons.Settings, 40, Theme.AccentTextBrush).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
            compact ? null : K.Text("Ajoute une clé TMDb", 22, FontWeights.Bold).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
            text, buttons);
        return v;
    }

    /// « Fiche indisponible » avec le message.
    public static FrameworkElement Failed(string message) => KCards.Unavailable("Fiche indisponible", Icons.Warning, message).Pad(0, 120, 0, 0);
}
