using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Strapontin.App.Ui;

/// Affiches du catalogue TMDb (recherche, Pour toi, rangées de l'accueil, Ma liste) : même page pour tout le monde,
/// la fiche de la bibliothèque si on a le titre, l'aperçu sinon.
static partial class KCards
{
    public static FrameworkElement TMDbShelf(string title, IReadOnlyList<TMDbSearchResult> results, bool grid = false,
                                             IReadOnlyDictionary<string, int>? availability = null)
    {
        if (results.Count == 0) return new Grid();
        int? Versions(TMDbSearchResult r) => availability?.TryGetValue(Media.MakeKey(r.Kind, r.Id), out var n) == true ? n : null;
        if (grid)
        {
            var g = new FlowGrid { Min = 160, Max = 160, Spacing = 26, RowSpacing = 30 };
            foreach (var r in results) g.Children.Add(TMDbPosterCard(r, Versions(r), null));
            return K.V(14, title.Length == 0 ? null : K.Text(title, 21, FontWeights.Bold), g).Pad(Theme.Margin, 0, Theme.Margin, 0);
        }
        return Shelf(title, results.Select(r => (UIElement)TMDbPosterCard(r, Versions(r))));
    }

    /// `versions` : versions trouvées sur l'indexeur (null = pas vérifié), en pastille sous l'affiche.
    public static FrameworkElement TMDbPosterCard(TMDbSearchResult result, int? versions = null, double? width = 160)
    {
        var key = Media.MakeKey(result.Kind, result.Id);
        var owned = LibraryStore.Shared.Media.ContainsKey(key);
        var art = new Grid { Background = PosterFill() };
        if (result.PosterPath == null) art.Children.Add(GenericPoster(result.Title, result.Kind, result.Year?.ToString()));
        else art.Children.Add(Images.View(TMDbClient.ImageUrl(result.PosterPath, "w342"), decodeWidth: 342));
        var box = new AspectBox(1.5, art) { CornerRadius = new CornerRadius(Theme.Corner) };
        if (owned) box.Children.Add(WatchedCheck().Tip("Téléchargé"));
        box.Children.Add(DownloadOverlay(key));
        box.Children.Add(StreamBadge(result.Kind, result.Id, result.Title, result.Year));
        // un film commencé (en streaming ou en fichier) : sa progression, comme sur les affiches de la bibliothèque
        if (result.Kind == MediaKind.Movie && Watch.Point(new TitleKey(MediaKind.Movie, result.Id)) is { InProgress: true } w)
            box.Children.Add(Strip(w.Fraction));
        if (!owned && versions is { } n)
        {
            var b = Badge(n > 0 ? $"{n} VERSION{(n > 1 ? "S" : "")}" : "INDISPONIBLE", n > 0 ? Theme.AccentBrush : Theme.Black(0.6));
            b.Margin = new Thickness(8);
            b.VerticalAlignment = VerticalAlignment.Bottom;
            b.Tip(n > 0 ? "Disponible au téléchargement : ouvre la fiche" : "Pas encore disponible au téléchargement (la fiche permet de suivre sa sortie)");
            box.Children.Add(b);
        }
        var meta = string.Join(" · ", new[] { result.Kind == MediaKind.Tv ? "Série" : "Film", result.Year?.ToString() }.OfType<string>());
        var card = Card(K.V(8, box, K.Text(result.Title, 13, FontWeights.SemiBold, lines: 1), K.Text(meta, 12, null, Theme.Secondary)),
            () => Nav.Shared.Open(key));
        if (width is { } wd) card.Width = wd;
        Motion.HoverScale(card, box, 1.04f, h =>
        {
            // survol : la fiche et son grand visuel sont chargés d'avance, l'ouverture est immédiate
            if (h && !owned && ForYouModel.Shared.Client() is { } c)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var m = await c.Details(result.Kind, result.Id);
                        UiThread.Post(() => Images.Prefetch(TMDbClient.ImageUrl(m.BackdropPath, "w1280")));
                    }
                    catch (Exception) { }
                });
        });
        return card;
    }

    public static TMDbSearchResult Result(MediaKind kind, int id, string title, int? year, string? poster) => new(id, kind, title, year, "", poster);
}

/// Rangées de l'accueil tirées des goûts (HomeRowsView.swift).
static class HomeRowsUi
{
    /// Les rangées personnalisées `from`..`to`, avec des squelettes tant que les premières ne sont pas arrivées.
    public static FrameworkElement PersonalRows(int from, int to, bool showSkeleton = false) => new Reactive(() =>
    {
        var m = HomeRowsModel.Shared;
        var v = K.V(42);
        foreach (var row in m.Rows.Skip(from).Take(to - from)) v.Children.Add(KCards.TMDbShelf(row.Title, row.Items));
        if (showSkeleton && m.Loading && m.Rows.Count < to)
            for (var i = 0; i < Math.Max(0, Math.Min(2, to - m.Rows.Count)); i++) v.Children.Add(KCards.SkeletonShelf("Choisis pour toi"));
        return v.Children.Count == 0 ? null : v;
    }, Reactive.On(HomeRowsModel.Shared, nameof(HomeRowsModel.Rows), nameof(HomeRowsModel.Loading)));

    /// « Parcourir par genre » : une tuile par genre, vers la page filtrable.
    public static FrameworkElement GenreTiles() => new Reactive(() =>
    {
        var tiles = HomeRowsModel.Shared.GenreTiles;
        if (tiles.Count == 0) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Padding = new Thickness(Theme.Margin, 4, Theme.Margin, 4) };
        foreach (var (id, name) in tiles) row.Children.Add(GenreTile(name, id, () => Nav.Shared.Open(GenreLink.Value(MediaKind.Movie, id))));
        var sv = new ScrollViewer
        {
            Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled, IsTabStop = false,
        };
        return K.V(14, K.Text("Parcourir par genre", 21, FontWeights.Bold).Pad(Theme.Margin, 0, Theme.Margin, 0), sv);
    }, Reactive.On(HomeRowsModel.Shared, nameof(HomeRowsModel.GenreTiles)));

    static FrameworkElement GenreTile(string name, int id, Action open)
    {
        var hue = (id * 37) % 360 / 360.0;
        var text = K.Text(name, 16, FontWeights.Bold, lines: 2);
        text.VerticalAlignment = VerticalAlignment.Bottom;
        var tile = new Border
        {
            Width = 170, Height = 88, CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Child = text,
            BorderBrush = Theme.White(0.1), BorderThickness = new Thickness(1.5),
            Background = new LinearGradientBrush
            {
                StartPoint = new(0, 0), EndPoint = new(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = Hsb(hue, 0.55, 0.55), Offset = 0 },
                    new GradientStop { Color = Hsb(hue, 0.7, 0.28), Offset = 1 },
                },
            },
        };
        var card = KCards.Card(tile, open);
        Motion.HoverScale(card, tile, 1.04f, h => tile.BorderBrush = Theme.White(h ? 0.5 : 0.1));
        return card;
    }

    /// Couleur depuis teinte, saturation, luminosité (0…1), comme `Color(hue:saturation:brightness:)`.
    public static Color Hsb(double h, double s, double v)
    {
        var i = (int)Math.Floor(h * 6) % 6;
        var f = h * 6 - Math.Floor(h * 6);
        double p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
        var (r, g, b) = i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
        return Color.FromArgb(255, (byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    /// Tendances et nouveautés du catalogue TMDb (l'ancien onglet « Découvrir »), une fois par lancement.
    static List<(string Title, List<TMDbSearchResult> Items)>? discover;
    static bool discoverFailed;

    public static FrameworkElement DiscoverRows()
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        void Show()
        {
            if (discover != null)
            {
                var v = K.V(42);
                foreach (var (t, items) in discover) v.Children.Add(KCards.TMDbShelf(t, items));
                host.Content = v;
            }
            else if (!discoverFailed && ForYouModel.Shared.Client() != null) host.Content = KCards.SkeletonShelf("Tendances");
            else host.Content = null;
        }
        Show();
        if (discover == null && ForYouModel.Shared.Client() is { } c)
        {
            _ = Load();
            async Task Load()
            {
                var t0 = Perf.Now;
                try
                {
                    var tm = c.Trending(MediaKind.Movie);
                    var tt = c.Trending(MediaKind.Tv);
                    var pm = c.Popular(MediaKind.Movie);
                    var pt = c.Popular(MediaKind.Tv);
                    await Task.WhenAll(tm, tt, pm, pt);
                    await UiThread.Switch();
                    discover = [("Films tendance", tm.Result), ("Séries tendance", tt.Result), ("Films populaires", pm.Result), ("Séries populaires", pt.Result)];
                    Perf.Log("accueil : tendances", t0);
                }
                catch (Exception) { await UiThread.Switch(); discoverFailed = true; }
                Show();
            }
        }
        return host;
    }

    /// « Titres similaires » en bas d'une fiche : chaque affiche ouvre sa fiche, le retour remonte la chaîne.
    public static FrameworkElement SimilarShelf(MediaKind kind, int tmdbId)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        if (ForYouModel.Shared.Client() is not { } c) return host;
        host.Content = KCards.SkeletonShelf("Titres similaires");
        _ = Load();
        async Task Load()
        {
            List<TMDbPick> rec = [], sim = [];
            try { rec = await c.Recommendations(kind, tmdbId, null); } catch (Exception) { }
            try { sim = await c.Similar(kind, tmdbId); } catch (Exception) { }
            await UiThread.Switch();
            var refused = ForYouModel.Shared.Reactions.Where(r => r.Value.Reaction == FeedReaction.Dislike).Select(r => r.Key).ToHashSet();
            var merged = SimilarTitles.Merge(rec, sim, Media.MakeKey(kind, tmdbId), refused);
            host.Content = merged.Count == 0 ? null : KCards.TMDbShelf("Titres similaires", merged.Select(p => p.AsResult).ToList());
        }
        return host;
    }
}

/// « genre:movie:28 » ouvre la page d'un genre.
static class GenreLink
{
    public static string Value(MediaKind kind, int id) => $"genre:{kind.Raw()}:{id}";

    public static (MediaKind Kind, int Id)? Parse(string s)
    {
        var p = s.Split(':');
        if (p.Length != 3 || p[0] != "genre" || MediaKindExt.Parse(p[1]) is not { } k || !int.TryParse(p[2], out var id)) return null;
        return (k, id);
    }
}
