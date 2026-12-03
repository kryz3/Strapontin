using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace Strapontin.App.Ui;

static partial class Pages
{
    public static FrameworkElement Search() => new SearchPage();
}

/// Recherche dans ce qu'on a : la même pour la page Recherche et Découvrir.
static class LibrarySearch
{
    public static List<LibraryItem> Items(string query)
    {
        var q = CatalogSearch.Fold(query.Trim());
        if (q.Length == 0) return [];
        return LibraryStore.Shared.Items.Where(i => CatalogSearch.Fold(SearchText(i)).Contains(q, StringComparison.Ordinal)).ToList();
    }

    /// Texte cherché pour une entrée : titres, genres, année, premiers acteurs.
    static string SearchText(LibraryItem i)
    {
        var parts = new List<string> { i.Title };
        if (i.Media is { } m)
        {
            parts.Add(m.OriginalTitle ?? "");
            parts.Add(string.Join(" ", m.Genres));
            parts.Add(string.Join(" ", (m.Cast ?? []).Take(5).Select(c => c.Name)));
        }
        if (i.Year is { } y) parts.Add(y.ToString());
        return string.Join(" ", parts);
    }

    /// Téléchargements pas encore dans la bibliothèque dont le titre correspond.
    public static List<DownloadEntry> Downloads(string query)
    {
        var q = CatalogSearch.Fold(query.Trim().ToLowerInvariant());
        if (q.Length == 0) return [];
        return DownloadsModel.Shared.VisibleEntries().Where(e =>
        {
            if (e.MediaKey is { } key && LibraryStore.Shared.Item(key) != null) return false;
            var text = string.Join(" ", e.Title, e.Media?.OriginalTitle ?? "", e.Torrents.FirstOrDefault()?.Name ?? "");
            return CatalogSearch.Fold(text).Contains(q, StringComparison.Ordinal);
        }).ToList();
    }
}

/// Page Recherche : un grand champ fixe en haut (les résultats passent dessous, dans un fondu), puis la bibliothèque,
/// les chaînes, le catalogue TMDb (films, séries, personnes) et les autres titres en streaming.
sealed class SearchPage : Grid
{
    readonly TextBox field;
    readonly Button clear;
    readonly Border fieldBox;
    readonly StackPanel results = new() { Spacing = 36, Padding = new Thickness(0, 172, 0, 40) };
    CancellationTokenSource? job;
    string? shown;

    public SearchPage()
    {
        var nav = Nav.Shared;
        Children.Add(Pages.Scroll(results));

        field = new TextBox
        {
            PlaceholderText = "Films, séries, acteurs, genres…", FontSize = 20, FontWeight = FontWeights.Medium,
            BorderThickness = new Thickness(0), Background = null, Padding = new Thickness(0, 4, 0, 4), MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center, Text = nav.Search,
        };
        // champ « nu » : c'est la boîte arrondie autour qui change au focus, comme sur Mac
        var none = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        foreach (var k in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused",
                                  "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            field.Resources[k] = none;
        field.Resources["TextControlForegroundFocused"] = Theme.White(1);
        field.Resources["TextControlPlaceholderForegroundFocused"] = Theme.Secondary;
        field.Resources["TextControlButtonForeground"] = none;   // pas la croix du système : la nôtre, à droite

        clear = K.Plain(Icons.Make(Icons.Close, 13, Theme.Secondary), () => { field.Text = ""; field.Focus(FocusState.Programmatic); });
        clear.Tip("Effacer");
        fieldBox = K.Box(K.Columns("Auto,*,Auto", Icons.Make(Icons.Search, 19, Theme.Secondary), field.Pad(12, 0, 12, 0), clear),
            new SolidColorBrush(KCards.Gray(0.15)), 16, new Thickness(20, 11, 20, 11), Theme.White(0.1));
        fieldBox.MaxWidth = 720;
        fieldBox.HorizontalAlignment = HorizontalAlignment.Left;
        fieldBox.BorderThickness = new Thickness(1);
        fieldBox.Tapped += (_, _) => field.Focus(FocusState.Pointer);
        field.GotFocus += (_, _) => Focused(true);
        field.LostFocus += (_, _) => Focused(false);

        var header = new Border
        {
            Padding = new Thickness(Theme.Margin, 62, Theme.Margin, 34), VerticalAlignment = VerticalAlignment.Top, Child = fieldBox,
            Background = new LinearGradientBrush
            {
                StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Theme.Background, Offset = 0 },
                    new GradientStop { Color = Theme.Background, Offset = 0.8 },
                    new GradientStop { Color = Color.FromArgb(0, Theme.Background.R, Theme.Background.G, Theme.Background.B), Offset = 1 },
                },
            },
        };
        Children.Add(header);

        field.TextChanged += (_, _) =>
        {
            clear.Visibility = field.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            nav.Search = field.Text;
            Apply(field.Text);
        };
        field.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || field.Text.Length == 0) return;
            field.Text = "";
            e.Handled = true;   // le premier Échap vide le champ, le suivant revient en arrière
        };
        this.Watch(nav, () => { if (field.Text != nav.Search) field.Text = nav.Search; }, nameof(Nav.Search));
        void FocusField() => field.Focus(FocusState.Programmatic);
        Loaded += (_, _) =>
        {
            nav.FocusSearch += FocusField;
            if (field.Text.Trim().Length == 0) FocusField();
        };
        Unloaded += (_, _) => { nav.FocusSearch -= FocusField; job?.Cancel(); };
        clear.Visibility = field.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Apply(field.Text);
    }

    void Focused(bool on)
    {
        fieldBox.Background = new SolidColorBrush(KCards.Gray(on ? 0.19 : 0.15));
        fieldBox.BorderBrush = on ? new SolidColorBrush(Theme.AccentText) { Opacity = 0.6 } : Theme.White(0.1);
    }

    void Apply(string text)
    {
        var q = text.Trim();
        if (q == shown) return;
        shown = q;
        job?.Cancel();
        results.Children.Clear();
        if (q.Length == 0)
        {
            results.Children.Add(K.Text("Cherche un film, une série, un acteur ou un genre : dans ta bibliothèque et dans tout le catalogue.",
                14, null, Theme.Secondary, wrap: true).Pad(Theme.Margin, 0, Theme.Margin, 0));
            return;
        }
        var ct = (job = new CancellationTokenSource()).Token;
        results.Children.Add(LibraryResults(q));
        results.Children.Add(ChannelResults(q, ct));
        results.Children.Add(new TMDbSearchSections(q, ct));
        results.Children.Add(StreamingTitles(q, ct));
    }

    static FrameworkElement LibraryResults(string q) => new Reactive(() =>
    {
        var mine = LibrarySearch.Items(q);
        var dls = LibrarySearch.Downloads(q);
        if (mine.Count + dls.Count == 0) return null;
        return KCards.Shelf("Dans ta bibliothèque",
            dls.Select(e => (UIElement)KCards.DownloadPosterCard(e)).Concat(mine.Select(i => (UIElement)KCards.PosterCard(i))));
    }, Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items)), Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries)));

    /// Les chaînes qui correspondent (instantané : l'index est cherché hors du fil de l'interface).
    static FrameworkElement ChannelResults(string q, CancellationToken ct)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var store = IPTVStore.Shared;
        if (!store.Configured) return host;
        var index = store.ChannelIndex;
        _ = Fill();
        async Task Fill()
        {
            var found = await Task.Run(() => index.Search(q, new HashSet<IPTVKind> { IPTVKind.Live }, 20));
            await UiThread.Switch();
            if (ct.IsCancellationRequested || found.Count == 0) return;
            host.Content = KCards.Shelf("Chaînes", found.Select(c => (UIElement)KCards.ChannelCard(c)));
        }
        return host;
    }

    /// Les titres IPTV trouvés par leur nom (ceux que TMDb ne connaît pas s'y retrouvent).
    static FrameworkElement StreamingTitles(string q, CancellationToken ct)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        async Task Fill()
        {
            var lookup = IPTVStore.Shared.VodLookup;
            var found = await Task.Run(() => lookup.Search(q, 30));
            await UiThread.Switch();
            if (ct.IsCancellationRequested) return;
            host.Content = found.Count == 0 ? null : KCards.Shelf("Autres titres en streaming", found.Select(r => (UIElement)KCards.VODCard(r)));
        }
        _ = Fill();
        // le catalogue arrive après l'ouverture de la page : on recherche à nouveau quand il change
        host.Watch(IPTVStore.Shared, () => { if (!ct.IsCancellationRequested) _ = Fill(); }, nameof(IPTVStore.VodLookup));
        return host;
    }
}

/// Résultats TMDb : une section Films et une section Séries, affichées tout de suite (squelettes), remplies chacune
/// dès que sa réponse arrive ; puis les pastilles de l'indexeur, sans bloquer les affiches. Saisie « calmée »
/// (300 ms) ; une réponse d'un ancien texte n'est jamais appliquée.
sealed class TMDbSearchSections : StackPanel
{
    readonly string query;
    readonly CancellationToken ct;
    readonly ContentControl movies = Host(), shows = Host(), peopleBefore = Host(), peopleAfter = Host();
    readonly Dictionary<MediaKind, List<TMDbSearchResult>> found = [];
    Dictionary<string, int>? availability;
    bool checking;

    static ContentControl Host() => new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    public TMDbSearchSections(string query, CancellationToken ct)
    {
        this.query = query;
        this.ct = ct;
        Spacing = 36;
        Children.Add(peopleBefore);
        Children.Add(movies);
        Children.Add(shows);
        Children.Add(peopleAfter);
        movies.Content = KCards.SkeletonShelf("Films");
        shows.Content = KCards.SkeletonShelf("Séries");
        if (query.Length >= 2) peopleAfter.Content = PeopleSkeleton();
        _ = Run();
    }

    ContentControl HostOf(MediaKind k) => k == MediaKind.Movie ? movies : shows;
    static string TitleOf(MediaKind k) => k == MediaKind.Movie ? "Films" : "Séries";

    async Task Run()
    {
        try { await Task.Delay(300, ct); }   // on attend que la frappe se calme
        catch (TaskCanceledException) { return; }
        await UiThread.Switch();
        if (ct.IsCancellationRequested) return;
        if (query.Length < 2)
        {
            movies.Content = KCards.SectionMessage("Films", "Aucun film trouvé.");
            shows.Content = KCards.SectionMessage("Séries", "Aucune série trouvée.");
            return;
        }
        if (ForYouModel.Shared.Client() is not { } c)
        {
            movies.Content = FicheUi.MissingTMDbKey(compact: true).Pad(Theme.Margin, 0, Theme.Margin, 0);
            shows.Content = null;
            peopleAfter.Content = null;
            return;
        }
        var t0 = Perf.Now;
        // films et séries en parallèle ; chaque section s'affiche dès que sa propre réponse arrive
        var m = Load(MediaKind.Movie, c, t0);
        var s = Load(MediaKind.Tv, c, t0);
        var p = LoadPeople(c);
        var all = (await m).Concat(await s).ToList();
        await p;
        await UiThread.Switch();
        var tracker = TrackerModel.Shared;
        if (ct.IsCancellationRequested || !tracker.Configured) return;
        var notOwned = all.Where(r => !LibraryStore.Shared.Media.ContainsKey(Media.MakeKey(r.Kind, r.Id))).ToList();
        if (notOwned.Count == 0) return;
        checking = true;
        Redraw();
        var counts = await tracker.Availability(query, notOwned, ct);
        await UiThread.Switch();
        if (ct.IsCancellationRequested) return;
        availability = counts;
        checking = false;
        Redraw();
    }

    async Task<List<TMDbSearchResult>> Load(MediaKind kind, TMDbClient c, long t0)
    {
        try
        {
            var list = await c.Search(kind, query, null);
            await UiThread.Switch();
            if (ct.IsCancellationRequested) return [];
            found[kind] = CatalogSearch.Rank(list, query);
            Draw(kind);
            Perf.Log($"recherche TMDb {(kind == MediaKind.Movie ? "films" : "séries")} « {query} »", t0);
            return list;
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            if (ct.IsCancellationRequested) return [];
            HostOf(kind).Content = KCards.SectionMessage(TitleOf(kind),
                e.Message == TMDbException.BadKey().Message ? "Clé TMDb refusée : vérifie-la dans Réglages › Fiches."
                    : "TMDb ne répond pas. Vérifie ta connexion, puis réessaie.", Icons.Warning);
            return [];
        }
    }

    void Redraw() { foreach (var k in found.Keys) Draw(k); }

    void Draw(MediaKind kind)
    {
        var list = found[kind];
        if (list.Count == 0)
        {
            HostOf(kind).Content = KCards.SectionMessage(TitleOf(kind), kind == MediaKind.Movie ? "Aucun film trouvé." : "Aucune série trouvée.");
            return;
        }
        IReadOnlyDictionary<string, int>? counts = null;
        if (availability is { Count: > 0 } a)
        {
            var merged = new Dictionary<string, int>(a);
            foreach (var (k, v) in TrackerModel.Shared.AvailabilityById) merged[k] = v;
            counts = merged;
        }
        HostOf(kind).Content = K.V(0, KCards.TMDbShelf(TitleOf(kind), list, availability: counts),
            checking ? K.Label("Recherche des versions à télécharger…", Icons.Antenna, 11, null, Theme.Secondary).Pad(Theme.Margin, 6, Theme.Margin, 0) : null);
    }

    async Task LoadPeople(TMDbClient c)
    {
        List<TMDbPerson> list;
        try { list = await c.SearchPeople(query); } catch (Exception) { list = []; }
        await UiThread.Switch();
        if (ct.IsCancellationRequested) return;
        // les personnes connues pour leurs rôles d'abord, sans les fiches vides
        var people = list.Where(p => p.ProfilePath != null || p.KnownFor.Count > 0).Take(20).ToList();
        // on cherche quelqu'un (« keanu », « villeneuve ») : ses fiches d'abord, puis les titres
        var q = CatalogSearch.Fold(query);
        var first = people.FirstOrDefault();
        var peopleFirst = first != null && q.Length >= 3 && CatalogSearch.Fold(first.Name).Contains(q, StringComparison.Ordinal)
                          && first.Popularity >= 3 && first.ProfilePath != null;
        var shelf = people.Count == 0 ? null : KCards.Shelf("Acteurs et équipe", people.Select(p => (UIElement)PersonCard(p)), 20);
        peopleBefore.Content = peopleFirst ? shelf : null;
        peopleAfter.Content = peopleFirst ? null : shelf;
    }

    static FrameworkElement PeopleSkeleton() => KCards.Shelf("Acteurs et équipe", Enumerable.Range(0, 8).Select(_ =>
        (UIElement)K.V(8, KCards.Skeleton(110, 110, 55), KCards.Skeleton(80, 10, 4).Align(HorizontalAlignment.Center, VerticalAlignment.Top)).Size(130)), 20).NoHit();

    public static FrameworkElement PersonCard(TMDbPerson person)
    {
        var photo = FicheUi.PersonPhoto(person.ProfilePath, person.Name, 110);
        photo.HorizontalAlignment = HorizontalAlignment.Center;
        var name = K.Text(person.Name, 13, FontWeights.SemiBold, lines: 1);
        var known = K.Text(string.Join(", ", person.KnownFor.Take(2)), 11, null, Theme.Secondary, lines: 1);
        foreach (var t in new[] { name, known }) { t.TextAlignment = TextAlignment.Center; t.HorizontalAlignment = HorizontalAlignment.Center; }
        var card = KCards.Card(K.V(8, photo, name, known), () => Nav.Shared.Open(PersonLink.Value(person.Id)));
        card.Width = 130;
        Motion.HoverScale(card, photo, 1.05f);
        return card;
    }
}
