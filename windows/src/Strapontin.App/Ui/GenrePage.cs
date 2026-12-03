using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Strapontin.App.Ui;

static partial class Pages
{
    public static FrameworkElement Genre(MediaKind kind, int genreId) => Scroll(new GenrePage(kind, genreId));
}

/// Un genre du catalogue : filtres (films ou séries, tri, époque, note, streaming), grille d'affiches, « Plus de titres ».
sealed class GenrePage : StackPanel
{
    enum Era { All, Y2020, Y2010, Y2000, Y1990, Older }

    static string EraTitle(Era e) => e switch
    {
        Era.Y2020 => "Depuis 2020", Era.Y2010 => "Années 2010", Era.Y2000 => "Années 2000", Era.Y1990 => "Années 90",
        Era.Older => "Avant 1990", _ => "Toutes les époques",
    };

    static (int? From, int? To) Range(Era e) => e switch
    {
        Era.Y2020 => (2020, null), Era.Y2010 => (2010, 2019), Era.Y2000 => (2000, 2009), Era.Y1990 => (1990, 1999),
        Era.Older => (null, 1989), _ => (null, null),
    };

    static readonly (DiscoverQuery.SortOrder Sort, string Title)[] Sorts =
        [(DiscoverQuery.SortOrder.Popular, "Populaires"), (DiscoverQuery.SortOrder.Rated, "Mieux notés"), (DiscoverQuery.SortOrder.Recent, "Plus récents")];
    static readonly (double Value, string Title)[] Ratings =
        [(0, "Toutes les notes"), (6, "Note 6 et plus"), (7, "Note 7 et plus"), (8, "Note 8 et plus")];

    MediaKind kind;
    int genreId;
    DiscoverQuery.SortOrder sort = DiscoverQuery.SortOrder.Popular;
    Era era = Era.All;
    double minRating = 6;
    bool streamingOnly, hideOwned = true;

    readonly List<TMDbSearchResult> results = [];
    int page;
    bool loading, exhausted;
    int generation;

    readonly TextBlock title = K.Text("", 30, FontWeights.Bold);
    readonly ContentControl filters = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    public GenrePage(MediaKind kind, int genreId)
    {
        this.kind = kind;
        this.genreId = genreId;
        Spacing = 22;
        Padding = new Thickness(0, 96, 0, 40);
        Children.Add(title.Pad(Theme.Margin, 0, Theme.Margin, 0));
        Children.Add(filters.Pad(Theme.Margin, 0, Theme.Margin, 0));
        Children.Add(body);
        Loaded += async (_, _) =>
        {
            await ForYouModel.Shared.EnsureGenres();
            await UiThread.Switch();
            Restart();
        };
        // « Dispo en streaming » n'apparaît que si la playlist a un catalogue
        this.Watch(IPTVStore.Shared, DrawFilters, nameof(IPTVStore.VodLookup));
        DrawFilters();
    }

    string GenreName => ForYouModel.Shared.GenreName(genreId, kind) ?? "Genre";

    void DrawFilters()
    {
        title.Text = $"{(kind == MediaKind.Movie ? "Films" : "Séries")} · {GenreName}";

        var kinds = new SelectorBar();
        var films = new SelectorBarItem { Text = "Films", IsSelected = kind == MediaKind.Movie };
        var series = new SelectorBarItem { Text = "Séries", IsSelected = kind == MediaKind.Tv };
        kinds.Items.Add(films);
        kinds.Items.Add(series);
        kinds.SelectionChanged += (_, _) => SwitchKind(kinds.SelectedItem == series ? MediaKind.Tv : MediaKind.Movie);

        var genres = ForYouModel.Shared.GenreList(kind);
        var genreBox = Combo(genres.Select(g => g.Name), Math.Max(0, genres.FindIndex(g => g.Id == genreId)), i =>
        {
            if (i < genres.Count) { genreId = genres[i].Id; DrawFilters(); Restart(); }
        });
        var sortBox = Combo(Sorts.Select(s => s.Title), Array.FindIndex(Sorts, s => s.Sort == sort), i => { sort = Sorts[i].Sort; Restart(); });
        var eras = Enum.GetValues<Era>();
        var eraBox = Combo(eras.Select(EraTitle), Array.IndexOf(eras, era), i => { era = eras[i]; Restart(); });
        var ratingBox = Combo(Ratings.Select(r => r.Title), Array.FindIndex(Ratings, r => r.Value == minRating), i => { minRating = Ratings[i].Value; Restart(); });

        var streaming = IPTVStore.Shared.VodLookup.Count > 0
            ? Check("Dispo en streaming", streamingOnly, v => { streamingOnly = v; Restart(); }) : null;
        var owned = Check("Masquer ce que j'ai déjà ou que j'ai refusé", hideOwned, v => { hideOwned = v; Restart(); });

        var row = new WrapRow(14, 10, kinds, genreBox, sortBox, eraBox, ratingBox, streaming, owned);
        filters.Content = row;
    }

    static ComboBox Combo(IEnumerable<string> items, int selected, Action<int> changed)
    {
        var box = new ComboBox { MinWidth = 140 };
        foreach (var s in items) box.Items.Add(s);
        box.SelectedIndex = selected;
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) changed(box.SelectedIndex); };
        return box;
    }

    static CheckBox Check(string text, bool on, Action<bool> changed)
    {
        var c = new CheckBox { Content = K.Text(text, 13), IsChecked = on, MinWidth = 0 };
        c.Click += (_, _) => changed(c.IsChecked == true);
        return c;
    }

    /// Les genres n'ont pas les mêmes numéros côté films et séries : on garde le même nom quand il existe.
    void SwitchKind(MediaKind k)
    {
        if (k == kind) return;
        var name = GenreName;
        var list = ForYouModel.Shared.GenreList(k);
        kind = k;
        int? same = list.Where(g => g.Name == name).Select(g => (int?)g.Id).FirstOrDefault()
            ?? list.Where(g => g.Name.Contains(name, StringComparison.CurrentCultureIgnoreCase) || name.Contains(g.Name, StringComparison.CurrentCultureIgnoreCase))
                .Select(g => (int?)g.Id).FirstOrDefault()
            ?? list.Select(g => (int?)g.Id).FirstOrDefault();
        genreId = same ?? genreId;
        DrawFilters();
        Restart();
    }

    void Restart()
    {
        generation++;
        results.Clear();
        page = 0;
        exhausted = false;
        loading = false;
        DrawBody();
        _ = LoadMore();
    }

    void DrawBody()
    {
        if (results.Count == 0 && loading) { body.Content = KCards.SkeletonShelf(""); return; }
        if (results.Count == 0)
        {
            body.Content = KCards.Unavailable("Rien avec ces filtres", Icons.Filter, streamingOnly
                ? "Aucun titre de ce genre dans ta playlist avec ces filtres. Enlève « Dispo en streaming » ou élargis l'époque."
                : "Élargis l'époque ou baisse la note minimale.").Pad(0, 40, 0, 0);
            return;
        }
        var more = exhausted ? null : (UIElement)(loading ? K.Spinner(18) : new Button { Content = "Plus de titres" }.Also(b => b.Click += (_, _) => _ = LoadMore()));
        if (more is FrameworkElement f) f.HorizontalAlignment = HorizontalAlignment.Center;
        body.Content = K.V(22, KCards.TMDbShelf("", results, grid: true), more);
    }

    async Task LoadMore()
    {
        if (loading || ForYouModel.Shared.Client() is not { } c) return;
        var gen = generation;
        loading = true;
        DrawBody();
        try
        {
            var (from, to) = Range(era);
            var added = 0;
            var owned = hideOwned ? ForYouModel.Shared.Excluded() : [];
            var have = results.Select(HomeRows.Key).ToHashSet();
            // avec « Dispo en streaming », on feuillette plus loin pour trouver assez de titres
            var maxPages = streamingOnly ? 6 : 1;
            for (var n = 0; n < maxPages; n++)
            {
                page++;
                var q = new DiscoverQuery
                {
                    Genres = [genreId], Sort = sort,
                    MinVotes = sort == DiscoverQuery.SortOrder.Recent ? 30 : sort == DiscoverQuery.SortOrder.Rated ? 300 : 100,
                    MinRating = minRating > 0 ? minRating : null, YearFrom = from, YearTo = to, Page = page,
                };
                List<TMDbPick> picks;
                try { picks = await c.Discover(kind, q); } catch (Exception) { return; }
                await UiThread.Switch();
                if (gen != generation) return;
                if (picks.Count == 0) { exhausted = true; break; }
                foreach (var p in picks)
                {
                    var r = new TMDbSearchResult(p.TmdbId, p.Kind, p.Title, p.Year, "", p.PosterPath);
                    var k = HomeRows.Key(r);
                    if (owned.Contains(k) || !have.Add(k)) continue;
                    if (streamingOnly && IPTVVOD.Find(r.Kind, r.Id, [r.Title], r.Year).Count == 0) continue;
                    results.Add(r);
                    added++;
                }
                if (added >= 20) break;
            }
            if (added == 0 && streamingOnly) exhausted = true;
        }
        finally
        {
            if (gen == generation) { loading = false; DrawBody(); }
        }
    }
}

/// Rangée qui passe à la ligne quand la place manque (filtres).
sealed class WrapRow : Panel
{
    readonly double spacing, lineSpacing;

    public WrapRow(double spacing, double lineSpacing, params UIElement?[] children)
    {
        this.spacing = spacing;
        this.lineSpacing = lineSpacing;
        foreach (var c in children) if (c != null) Children.Add(c);
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
    {
        double x = 0, y = 0, line = 0, width = 0;
        foreach (var c in Children)
        {
            c.Measure(new Windows.Foundation.Size(available.Width, double.PositiveInfinity));
            var s = c.DesiredSize;
            if (x > 0 && x + s.Width > available.Width) { y += line + lineSpacing; x = 0; line = 0; }
            x += s.Width + spacing;
            line = Math.Max(line, s.Height);
            width = Math.Max(width, x - spacing);
        }
        return new Windows.Foundation.Size(double.IsInfinity(available.Width) ? width : available.Width, y + line);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
    {
        double x = 0, y = 0, line = 0;
        var row = new List<UIElement>();
        void Flush()
        {
            // les éléments d'une ligne sont centrés verticalement entre eux
            var cx = 0.0;
            foreach (var c in row)
            {
                var s = c.DesiredSize;
                c.Arrange(new Windows.Foundation.Rect(cx, y + (line - s.Height) / 2, s.Width, s.Height));
                cx += s.Width + spacing;
            }
            row.Clear();
        }
        foreach (var c in Children)
        {
            var s = c.DesiredSize;
            if (x > 0 && x + s.Width > final.Width) { Flush(); y += line + lineSpacing; x = 0; line = 0; }
            row.Add(c);
            x += s.Width + spacing;
            line = Math.Max(line, s.Height);
        }
        Flush();
        return final;
    }
}
