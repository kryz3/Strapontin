using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI;

namespace Strapontin.App.Ui;

static partial class Pages
{
    /// « Indexeur » (Indexeur Torznab) : recherche, liste de suivi et journal.
    public static FrameworkElement Tracker() => new TrackerPage();
}

sealed class TrackerPage : Grid
{
    enum Pane { Search, Follows, Log }

    readonly TrackerModel model = TrackerModel.Shared;
    Pane pane = Pane.Search;
    string query = "";
    MediaKind? kind;

    public TrackerPage()
    {
        Background = Theme.Brush(Theme.Background);
        Padding = new Thickness(Theme.Margin, 80, Theme.Margin, 20);
        var body = new Reactive(Build, Reactive.On(model, nameof(TrackerModel.Follows), nameof(TrackerModel.Error), nameof(TrackerModel.SourceWarnings)));
        Children.Add(body);
        Loaded += (_, _) =>
        {
            model.Start();
            if (!model.Configured) return;
            if (model.SearchContext is { } m)
            {
                // ouvert depuis une fiche (« Chercher autrement ») : on part de son titre original
                query = m.OriginalTitle ?? m.Title;
                kind = m.Kind;
                model.Search(query, kind);
                body.Rebuild();
            }
            else if (model.Results.Count == 0 && !model.Searching) model.Search("", null);   // les nouveautés
        };
        Unloaded += (_, _) => model.SearchContext = null;
    }

    UIElement Build()
    {
        if (!model.Configured)
        {
            var open = new Button { Content = "Ouvrir les réglages", Style = Shell.AccentStyle(), HorizontalAlignment = HorizontalAlignment.Center };
            open.Click += (_, _) => Nav.Shared.Open("settings:indexer");
            return K.V(14, KCards.Unavailable("Aucun indexeur branché", Icons.Search,
                "Renseigne l'adresse de l'API Torznab de ton indexeur (Jackett, Prowlarr…) et ta clé API dans les réglages."), open)
                .Align(HorizontalAlignment.Stretch, VerticalAlignment.Center);
        }
        var title = K.Text(model.SearchContext is { } ctx ? $"Indexeur · {ctx.Title}" : "Indexeur", 30, FontWeights.Bold);
        var bar = new SelectorBar();
        foreach (var (p, label) in new[] { (Pane.Search, "Recherche"), (Pane.Follows, $"Suivis ({model.Follows.Count})"), (Pane.Log, "Journal") })
            bar.Items.Add(new SelectorBarItem { Text = label, Tag = p, IsSelected = p == pane });
        var content = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        void Show() => content.Content = pane switch { Pane.Search => SearchPane(), Pane.Follows => FollowsPane(), _ => LogPane() };
        bar.SelectionChanged += (_, _) => { if (bar.SelectedItem?.Tag is Pane p) { pane = p; Show(); } };
        Show();
        var top = K.V(10, title, bar,
            model.Error is { } e ? K.Label(e, Icons.Warning, 13, null, FicheUi.Orange)
                // une source en panne : les résultats des autres restent affichés
                : model.SourceWarnings is { } w ? K.Label("Source indisponible, résultats des autres sources seulement. " + w, Icons.Warning, 12, null, Theme.Secondary)
                : null);
        var g = new Grid { RowSpacing = 10 };
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(top);
        SetRow(content, 1);
        g.Children.Add(content);
        return g;
    }

    // MARK: recherche

    UIElement SearchPane()
    {
        var box = new TextBox { PlaceholderText = "Titre, ou vide pour les nouveautés", Text = query };
        box.TextChanged += (_, _) => query = box.Text;
        var kinds = new ComboBox { Width = 110, Items = { "Tout", "Films", "Séries" }, SelectedIndex = kind == MediaKind.Movie ? 1 : kind == MediaKind.Tv ? 2 : 0 };
        kinds.SelectionChanged += (_, _) => kind = kinds.SelectedIndex switch { 1 => MediaKind.Movie, 2 => MediaKind.Tv, _ => null };
        var go = new Button { Content = "Chercher", Style = Shell.AccentStyle() };
        go.Click += (_, _) => model.Search(query, kind);
        box.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { model.Search(query, kind); e.Handled = true; } };
        var spinner = K.Spinner(16);
        spinner.Watch(model, () => spinner.Visibility = model.Searching ? Visibility.Visible : Visibility.Collapsed, true, nameof(TrackerModel.Searching));
        var row = K.Columns("*,Auto,Auto,Auto", box, kinds.Pad(8, 0, 0, 0), go.Pad(8, 0, 0, 0), spinner.Pad(10, 0, 0, 0));
        var table = new Reactive(() => ResultsTable.Make(model.Results, item =>
            model.GrabManually(item, TrackerModel.Destination(ReleaseInfo.Parse(item.ReleaseName).Season != null ? MediaKind.Tv : MediaKind.Movie)), model.Sent),
            Reactive.On(model, nameof(TrackerModel.Results), nameof(TrackerModel.Sent)));
        var g = new Grid { RowSpacing = 10 };
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(row);
        SetRow(table, 1);
        g.Children.Add(table);
        return g;
    }

    // MARK: suivis

    UIElement FollowsPane()
    {
        var check = K.Link("Vérifier maintenant", () => _ = model.CheckNew(), 13);
        var last = K.Text("", 13, null, Theme.Secondary);
        last.Watch(model, () => last.Text = model.LastCheck is { } d ? $"Dernier passage : {d.ToLocalTime():HH:mm}" : "Pas encore de passage", true, nameof(TrackerModel.LastCheck));
        var v = K.V(8, K.Columns("*,Auto", last, check));
        foreach (var f in model.Follows)
        {
            var text = K.V(2, K.Text(f.Title, 15, FontWeights.SemiBold),
                K.Text(f.Kind == MediaKind.Tv ? $"Nouveaux épisodes à partir de la saison {f.FromSeason}" : "Dès qu'une version correspond à tes préférences", 12, null, Theme.Secondary));
            var id = f.Id;
            v.Children.Add(K.Box(K.Columns("Auto,*,Auto", Icons.Make(f.Kind == MediaKind.Tv ? Icons.Tv : Icons.Film, 16, Theme.Secondary).Pad(0, 0, 14, 0),
                text, K.Link("Ne plus suivre", () => model.Unfollow(id), 13)), Theme.White(0.04), 10, new Thickness(14, 10, 14, 10)));
        }
        v.Children.Add(K.Text("Pour suivre un film ou une série, ouvre sa fiche et touche la cloche (ou le bouton ↓ sur une fiche de ta bibliothèque).",
            12, null, Theme.Secondary, wrap: true).Pad(0, 8, 0, 0));
        return Pages.Scroll(v);
    }

    UIElement LogPane()
    {
        var list = new Reactive(() =>
        {
            var v = new StackPanel { Spacing = 2 };
            foreach (var line in model.Log)
                v.Children.Add(K.Text(line, 12, null, Theme.White(0.85)).Also(t => { t.FontFamily = new("Cascadia Mono,Consolas"); t.IsTextSelectionEnabled = true; t.TextWrapping = TextWrapping.Wrap; }));
            return v;
        }, Reactive.On(model, nameof(TrackerModel.Log)));
        return Pages.Scroll(list);
    }
}

/// Tableau de résultats Torznab (onglet Indexeur, fiches) : nom, langue, qualité, taille, sources, date, télécharger.
static class ResultsTable
{
    const string Columns = "*,70,150,80,44,96,36";

    public static FrameworkElement Make(IReadOnlyList<TorznabItem> items, Action<TorznabItem> download, IReadOnlySet<string> sent)
    {
        var header = K.Columns(Columns, Head("Nom"), Head("Langue"), Head("Qualité"), Head("Taille"), Head("S"), Head("Date"), null);
        header.Padding = new Thickness(10, 0, 10, 6);
        var rows = new StackPanel { Spacing = 1 };
        foreach (var it in items) rows.Children.Add(Row(it, download, sent.Contains(it.Id)));
        var g = new Grid();
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(header);
        var scroll = Pages.Scroll(rows);
        Grid.SetRow(scroll, 1);
        g.Children.Add(scroll);
        return g;
    }

    static TextBlock Head(string t) => K.Text(t, 11, FontWeights.SemiBold, Theme.Secondary);

    static FrameworkElement Row(TorznabItem it, Action<TorznabItem> download, bool sent)
    {
        var info = ReleaseInfo.Parse(it.ReleaseName);
        var name = K.Text(it.ReleaseName, 13, null, null, lines: 1).Tip(it.SiteTitle ?? it.Title);
        var seeders = K.Text(it.Seeders?.ToString() ?? "", 13, null, (it.Seeders ?? 0) > 0 ? FicheUi.Green : Theme.Secondary);
        UIElement action = sent
            ? Icons.Make(Icons.Check, 15, FicheUi.Green).Tip("Envoyé au téléchargement")
            : K.Plain(Icons.Make(Icons.Download, 15), () => download(it)).Tip(it.IsFreeleech ? "Télécharger (freeleech)" : "Télécharger");
        var row = K.Columns(Columns, name.Pad(0, 0, 10, 0), K.Text(info.Language?.Label() ?? "?", 13, null, Theme.Secondary),
            K.Text(info.Quality ?? "", 13, null, Theme.Secondary, lines: 1), K.Text(Format.Size(it.Size), 13), seeders,
            K.Text(it.Published?.ToLocalTime().ToString("d MMM yyyy", Format.Fr) ?? "", 12, null, Theme.Secondary), action);
        var box = new Border { Child = row, Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(6), Background = Theme.White(0.0) };
        box.PointerEntered += (_, _) => box.Background = Theme.White(0.06);
        box.PointerExited += (_, _) => box.Background = Theme.White(0.0);
        box.DoubleTapped += (_, _) => { if (!sent) download(it); };
        box.Menu(() =>
        {
            var m = new MenuFlyout();
            m.Items.Add(KCards.Item("Télécharger", () => download(it)));
            if (it.DetailsUrl is { Length: > 0 } u && Uri.TryCreate(u, UriKind.Absolute, out _)) m.Items.Add(KCards.Item("Voir la page de cette version", () => Shell.Open(u)));
            return m;
        });
        return box;
    }
}
