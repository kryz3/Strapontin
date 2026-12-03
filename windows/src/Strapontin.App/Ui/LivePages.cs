using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Strapontin.App.Ui;

static partial class Pages
{
    /// Onglet « En direct », dans le langage des autres pages : une grande chaîne en tête avec son programme, puis des
    /// rangées (Favoris, Récentes, un rang par groupe), la barre des pays, la recherche et le guide des programmes.
    public static FrameworkElement Live() => new LivePage();

    /// Toutes les chaînes d'un groupe (« Tout voir » au bout d'une rangée).
    public static FrameworkElement LiveGroup(string group)
    {
        var v = K.V(18, K.Text(group, 30, FontWeights.Bold));
        var grid = new FlowGrid { Min = 220, Max = 260, Spacing = 22, RowSpacing = 26 };
        foreach (var c in IPTVStore.Shared.LiveRows().FirstOrDefault(r => r.Title == group).Channels ?? []) grid.Children.Add(KCards.ChannelCard(c, null));
        v.Children.Add(grid);
        v.Padding = new Thickness(Theme.Margin, 96, Theme.Margin, 40);
        var s = Scroll(v);
        s.Background = Theme.Brush(Theme.Background);
        return s;
    }

    /// Fiche d'un titre IPTV sans fiche TMDb : lecture et reprise, épisodes par saison pour une série.
    public static FrameworkElement VodDetail(string id)
    {
        var store = IPTVStore.Shared;
        var s = Scroll(null!);
        s.Background = Theme.Brush(Theme.Background);
        if (store.Remembered(id) is not { } r)
        {
            s.Content = KCards.Unavailable("Titre introuvable", Icons.Warning).Pad(0, 160, 0, 0);
            return s;
        }
        var title = VODTitle.Clean(r.Name);
        var kind = r.Kind == IPTVKind.Series ? MediaKind.Tv : MediaKind.Movie;
        var poster = new Grid { Width = 200, Height = 300, Background = new SolidColorBrush(KCards.Gray(0.16)), CornerRadius = new CornerRadius(Theme.Corner) };
        if (r.Poster is { Length: > 0 } p) poster.Children.Add(Images.View(p));
        else poster.Children.Add(KCards.GenericPoster(title, kind));
        var meta = string.Join(" · ", new[] { kind == MediaKind.Tv ? "Série" : "Film", r.Year?.ToString(), IPTVVOD.SourceLabel(r.Name) }.Where(x => !string.IsNullOrEmpty(x)));
        var info = K.V(12, K.Text(title, 40, FontWeights.Bold, wrap: true), K.Text(meta, 14, null, Theme.Secondary),
            K.Text(r.Name, 11, null, Theme.White(0.35)).Also(t => t.IsTextSelectionEnabled = true));
        if (r.Kind == IPTVKind.Movie && store.Url(r) is { } url)
            info.Children.Add(new Reactive(() =>
            {
                var pr = store.Progress.GetValueOrDefault("stream:" + r.Id);
                var resume = pr is { Length: >= 2 } && pr[0] > 30 && pr[0] < pr[1] * 0.95;
                return KCards.PlayPill(resume ? "Reprendre" : "Lire", () => IPTVVOD.Play(url, null, title, progressKey: "stream:" + r.Id));
            }, Reactive.On(store, nameof(IPTVStore.Progress))).Pad(0, 6, 0, 0));
        info.VerticalAlignment = VerticalAlignment.Bottom;
        var head = K.Columns("Auto,*", poster, info);
        head.ColumnSpacing = 28;
        var v = K.V(30, head.Pad(Theme.Margin, 110, Theme.Margin, 0));
        if (r.Kind == IPTVKind.Series)
        {
            v.Children.Add(VodEpisodes(r, title).Pad(Theme.Margin, 0, Theme.Margin, 0));
            _ = store.LoadEpisodes(r);
        }
        v.Padding = new Thickness(0, 0, 0, 40);
        s.Content = v;
        return s;
    }

    static FrameworkElement VodEpisodes(VODRef r, string title)
    {
        var store = IPTVStore.Shared;
        int? season = null;
        Reactive? view = null;
        view = new Reactive(() =>
        {
            var loaded = store.Episodes.TryGetValue(r.Id, out var list);
            list ??= [];
            var seasons = list.Select(e => e.Season).Distinct().Order().ToList();
            var shown = season ?? (seasons.Count > 0 ? seasons[0] : 1);
            var tabs = K.H(18, [.. seasons.Select(s => (UIElement)K.Plain(K.Text($"Saison {s}", 18, FontWeights.Bold, Theme.White(s == shown ? 1 : 0.4)),
                () => { season = s; view!.Rebuild(); }))]);
            var v = K.V(14, tabs);
            if (!loaded) v.Children.Add(KCards.Skeleton(double.NaN, 80, 10));
            foreach (var e in list.Where(e => e.Season == shown))
            {
                var key = $"stream:{r.Id}:{e.Season}:{e.Episode}";
                var pic = new Grid { Width = 160, Height = 90, Background = new SolidColorBrush(KCards.Gray(0.16)), CornerRadius = new CornerRadius(8) };
                if (e.Still is { Length: > 0 } still) pic.Children.Add(Images.View(still));
                pic.Children.Add(Icons.Make(Icons.Play, 14, Theme.White(0.8)).Align(HorizontalAlignment.Center, VerticalAlignment.Center));
                var text = K.V(4, K.Text($"ÉPISODE {e.Episode}", 10, FontWeights.Black, Theme.Secondary), K.Text(e.Title, 14, FontWeights.SemiBold, lines: 1),
                    e.Plot is { Length: > 0 } plot ? K.Text(plot, 12, null, Theme.Secondary, lines: 2) : null);
                text.VerticalAlignment = VerticalAlignment.Center;
                var row = K.Columns("Auto,*", pic, text);
                row.ColumnSpacing = 14;
                v.Children.Add(KCards.Card(row, () => IPTVVOD.Play(e.Url, null, title, $"Saison {e.Season}, épisode {e.Episode} · {e.Title}", key)));
            }
            return v;
        }, Reactive.On(store, nameof(IPTVStore.Episodes)));
        return view;
    }
}

sealed class LivePage : Grid
{
    const string Prompt = "Chaîne, numéro, groupe…";
    readonly Reactive body;
    string query = "";
    List<IPTVEntry> results = [];
    CancellationTokenSource? job;
    bool guideMode = Defaults.Get<bool>("liveGuideMode");
    TextBox? focusedField;

    public LivePage()
    {
        var store = IPTVStore.Shared;
        Background = Theme.Backdrop();
        body = new Reactive(Build, Reactive.On(store, nameof(IPTVStore.Configured), nameof(IPTVStore.Channels), nameof(IPTVStore.Favorites),
            nameof(IPTVStore.Recents), nameof(IPTVStore.Country), nameof(IPTVStore.ChannelCountries), nameof(IPTVStore.FavoriteCountries),
            nameof(IPTVStore.Loading), nameof(IPTVStore.Error)));
        Children.Add(Pages.Scroll(body));
        Unloaded += (_, _) => job?.Cancel();
    }

    UIElement Build()
    {
        var store = IPTVStore.Shared;
        var v = new StackPanel { Spacing = 36, Padding = new Thickness(0, 0, 0, 40) };
        if (!store.Configured)
        {
            v.Children.Add(Header().Pad(Theme.Margin, 96, Theme.Margin, 0));
            v.Children.Add(SetupNotice());
        }
        else if (store.Channels.Count == 0 && !store.Loading && store.Error is { } e)
        {
            v.Children.Add(Header().Pad(Theme.Margin, 96, Theme.Margin, 0));
            var retry = new Button { Content = "Réessayer", Style = Shell.AccentStyle(), HorizontalAlignment = HorizontalAlignment.Center };
            retry.Click += (_, _) => _ = store.Reload(true);
            var msg = K.Text(e, 13, null, Theme.Secondary, wrap: true);
            msg.TextAlignment = TextAlignment.Center;
            msg.MaxWidth = 520;
            msg.HorizontalAlignment = HorizontalAlignment.Center;
            v.Children.Add(K.V(14, Icons.Make(Icons.Warning, 34, Theme.Secondary).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
                K.Text("Chaînes indisponibles", 20, FontWeights.Bold).Align(HorizontalAlignment.Center, VerticalAlignment.Top), msg, retry).Pad(0, 60, 0, 0));
        }
        else if (query.Length > 0)
        {
            v.Children.Add(Header().Pad(Theme.Margin, 96, Theme.Margin, 0));
            if (store.ChannelCountries.Count > 0) v.Children.Add(CountryBar());
            var found = results.Where(store.InCountry).ToList();
            v.Children.Add(Grid(found, found.Count == 0
                ? $"Aucune chaîne pour « {query} »" + (store.Country is { } c ? $" en {IPTVCountry.Label(c)}" : "") : "Chaînes"));
        }
        else
        {
            v.Children.Add(Featured() is { } f ? Hero(f) : Header().Pad(Theme.Margin, 96, Theme.Margin, 0));
            var modes = new SelectorBar();
            var chans = new SelectorBarItem { Text = "Chaînes", IsSelected = !guideMode };
            var guide = new SelectorBarItem { Text = "Guide", IsSelected = guideMode };
            modes.Items.Add(chans);
            modes.Items.Add(guide);
            modes.SelectionChanged += (_, _) =>
            {
                guideMode = modes.SelectedItem == guide;
                Defaults.Set("liveGuideMode", guideMode);
                body.Rebuild();
            };
            var bar = K.Columns("*,Auto,Auto", store.ChannelCountries.Count > 0 ? CountryBar() : null, modes, SearchField().Pad(14, 0, Theme.Margin, 0));
            v.Children.Add(bar);
            if (guideMode)
            {
                // favoris d'abord, puis les chaînes du pays choisi
                var favs = store.FavoriteChannels;
                var ids = favs.Select(c => c.Id).ToHashSet();
                v.Children.Add(new LiveGuide([.. favs, .. store.LiveRows().SelectMany(r => r.Channels).Where(c => !ids.Contains(c.Id))]));
            }
            else
            {
                if (store.FavoriteChannels is { Count: > 0 } favs) v.Children.Add(Row("Favoris", favs, reorder: true));
                if (store.RecentChannels is { Count: > 0 } recents) v.Children.Add(Row("Récentes", [.. recents.Take(15)]));
                if (store.Channels.Count == 0 && store.Loading) v.Children.Add(KCards.SkeletonShelf("Chaînes"));
                else
                {
                    if (store.Error is { } err)
                        v.Children.Add(K.Label(err, Icons.Warning, 13, null, FicheUi.Orange).Pad(Theme.Margin, 0, Theme.Margin, 0));
                    foreach (var (title, list) in store.LiveRows())
                    {
                        var cards = list.Take(30).Select(c => (UIElement)KCards.ChannelCard(c)).ToList();
                        if (list.Count > 30) cards.Add(MoreCard(title, list.Count));
                        v.Children.Add(KCards.Shelf(title, cards));
                    }
                }
            }
        }
        return v;
    }

    /// La chaîne en tête : celle qu'on regarde, sinon le premier favori, sinon la dernière regardée.
    static IPTVEntry? Featured()
    {
        var store = IPTVStore.Shared;
        if (PlayerSession.Current is { IsLive: true } s && s.Queue.FirstOrDefault()?.Live?.Entry is { } e) return e;
        return store.FavoriteChannels.FirstOrDefault() ?? store.RecentChannels.FirstOrDefault() ?? store.LiveRows().FirstOrDefault().Channels?.FirstOrDefault();
    }

    FrameworkElement Header()
    {
        var store = IPTVStore.Shared;
        return K.Columns("Auto,Auto,*,Auto", K.Text("En direct", 30, FontWeights.Bold),
            store.Loading ? K.Spinner(16).Pad(20, 0, 0, 0) : null, null,
            store.Configured ? SearchField() : null);
    }

    /// Champ de recherche compact (la frappe ne fige jamais l'interface : recherche hors du fil principal).
    FrameworkElement SearchField()
    {
        var box = new TextBox { PlaceholderText = Prompt, Text = query, Width = 320, CornerRadius = new CornerRadius(18), FontSize = 14 };
        box.TextChanged += (_, _) =>
        {
            if (box.Text == query) return;
            query = box.Text;
            focusedField = box;
            Search();
        };
        if (focusedField != null && query.Length > 0) box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectionStart = box.Text.Length; };
        return box;
    }

    void Search()
    {
        job?.Cancel();
        var q = query;
        var store = IPTVStore.Shared;
        if (q.Length == 0) { results = []; body.Rebuild(); return; }
        var ct = (job = new CancellationTokenSource()).Token;
        var index = store.ChannelIndex;
        var favs = store.Favorites.ToHashSet();
        var country = store.Country;
        var t0 = Perf.Now;
        _ = Run();
        async Task Run()
        {
            var found = await Task.Run(() => index.Search(q, new HashSet<IPTVKind> { IPTVKind.Live }, 300, favs, country));
            await UiThread.Switch();
            if (ct.IsCancellationRequested) return;
            Perf.Log($"recherche chaînes {q.Length} lettres, {found.Count} trouvées", t0);
            results = found;
            body.Rebuild();
        }
    }

    static FrameworkElement Grid(List<IPTVEntry> list, string title)
    {
        var grid = new FlowGrid { Min = 220, Max = 260, Spacing = 22, RowSpacing = 26 };
        foreach (var c in list) grid.Children.Add(KCards.ChannelCard(c, null));
        return K.V(14, K.Text(title, 21, FontWeights.Bold), grid).Pad(Theme.Margin, 0, Theme.Margin, 0);
    }

    static FrameworkElement Row(string title, List<IPTVEntry> list, bool reorder = false)
    {
        var store = IPTVStore.Shared;
        return KCards.Shelf(title, list.Select((c, i) =>
        {
            var card = KCards.ChannelCard(c);
            if (reorder)
                card.Menu(() =>
                {
                    var m = new MenuFlyout();
                    m.Items.Add(KCards.Item("Déplacer à gauche", () => store.MoveFavorite(i, Math.Max(0, i - 1))).Also(x => x.IsEnabled = i > 0));
                    m.Items.Add(KCards.Item("Déplacer à droite", () => store.MoveFavorite(i, Math.Min(list.Count, i + 2))).Also(x => x.IsEnabled = i < list.Count - 1));
                    m.Items.Add(new MenuFlyoutSeparator());
                    m.Items.Add(KCards.Item("Retirer des favoris", () => store.ToggleFavorite(c)));
                    return m;
                });
            return (UIElement)card;
        }));
    }

    /// Carte « Tout voir » au bout d'une rangée, au format des cartes de chaîne.
    static UIElement MoreCard(string group, int count)
    {
        var box = new AspectBox(9.0 / 16, new Border { Background = Theme.White(0.07) },
            K.V(6, Icons.Make("", 22).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
                K.Text("Tout voir", 14, FontWeights.SemiBold).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
                K.Text($"{count} chaînes", 11, null, Theme.Secondary).Align(HorizontalAlignment.Center, VerticalAlignment.Top)).Align(HorizontalAlignment.Center, VerticalAlignment.Center))
        { CornerRadius = new CornerRadius(Theme.Corner) };
        var card = KCards.Card(box, () => Nav.Shared.Open("livegroup:" + group));
        card.Width = 240;
        card.VerticalAlignment = VerticalAlignment.Top;
        Motion.HoverScale(card, box, 1.04f, h => ((Border)box.Children[0]).Background = Theme.White(h ? 0.12 : 0.07));
        return card;
    }

    /// Aucune playlist : comment en ajouter une.
    static FrameworkElement SetupNotice()
    {
        var text = K.Text("Dans Réglages › TV et streaming, ajoute l'adresse de ta playlist ou ton compte (serveur, identifiant, mot de passe). Les chaînes arrivent ici ; les films et séries se regardent depuis leur fiche, « Lire · Streaming ».",
            13, null, Theme.Secondary, wrap: true);
        text.TextAlignment = TextAlignment.Center;
        text.MaxWidth = 480;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var v = K.V(12, Icons.Make(Icons.Tv, 44, Theme.AccentTextBrush).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
            K.Text("Ajoute ta TV en streaming", 22, FontWeights.Bold).Align(HorizontalAlignment.Center, VerticalAlignment.Top), text,
            KCards.SmallPill("Ajouter une playlist", Icons.Add, true, () => Nav.Shared.OpenRoot("settings:iptv")).Align(HorizontalAlignment.Center, VerticalAlignment.Top));
        return v.Pad(0, 80, 0, 0);
    }

    // MARK: en tête

    /// La chaîne, ce qui passe et ensuite, comme le grand visuel des autres pages.
    static FrameworkElement Hero(IPTVEntry channel)
    {
        var store = IPTVStore.Shared;
        _ = store.LoadShortEPG(channel);
        return new Reactive(() =>
        {
            var (now, next) = store.NowNext(channel);
            var g = new Grid { Height = 400 };
            // le logo en grand, flouté, comme fond ; puis le même dégradé que les fiches
            if (!string.IsNullOrEmpty(channel.Logo))
            {
                var blurred = Images.View(channel.Logo, Stretch.UniformToFill, 64);
                blurred.Opacity = 0.35;
                g.Children.Add(blurred);
            }
            g.Children.Add(new Border { Background = new LinearGradientBrush
            {
                StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(191, 41, 41, 41), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(191, Theme.Background.R, Theme.Background.G, Theme.Background.B), Offset = 1 },
                },
            } });
            g.Children.Add(KCards.BottomShade(0.4, 0.85));

            var tags = K.H(10, K.Box(K.Text("EN DIRECT", 11, FontWeights.Black), Theme.AccentBrush, 4, new Thickness(7, 3, 7, 3)),
                channel.Number is { } n ? K.Text($"{n}", 13, FontWeights.Bold, Theme.White(0.7)) : null,
                K.Text((store.GroupTitle.GetValueOrDefault(channel.Id) ?? channel.Group).ToUpperInvariant(), 11, FontWeights.Black, Theme.White(0.6)).Also(t => t.CharacterSpacing = 60));
            tags.VerticalAlignment = VerticalAlignment.Center;
            var v = K.V(14, tags, K.Text(channel.Name, 46, FontWeights.Bold, lines: 1));
            if (now is { } p)
            {
                var span = (p.Stop - p.Start).TotalSeconds;
                var done = span > 0 ? Math.Clamp((DateTimeOffset.Now - p.Start).TotalSeconds / span, 0, 1) : 0;
                var bar = new ProgressBar { Value = done * 100, Maximum = 100, MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Left, Foreground = Theme.AccentBrush };
                bar.Width = 360;
                v.Children.Add(K.V(6, K.Text(p.Title, 17, FontWeights.SemiBold, Theme.White(0.9), lines: 1), bar,
                    next is { } x ? K.Text($"Ensuite : {x.Title} · {x.Start.ToLocalTime():HH:mm}", 13, null, Theme.White(0.7), lines: 1) : null));
            }
            var fav = store.IsFavorite(channel);
            var star = KCards.CircleButton(fav ? Icons.StarFill : Icons.Star, () => store.ToggleFavorite(channel), fav ? "Retirer des favoris" : "Ajouter aux favoris");
            if (fav) star.Foreground = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xD6, 0x0A));
            if (star.Content is FontIcon icon && fav) icon.Foreground = star.Foreground;
            v.Children.Add(K.H(12, KCards.PlayPill("Regarder", () => PlayerSession.PlayLive(channel)), star).Pad(0, 6, 0, 0));
            v.VerticalAlignment = VerticalAlignment.Bottom;
            var logo = KCards.ChannelLogo(channel.Logo, channel.Name, collapsed: new Windows.Foundation.Size(300, 170));
            logo.VerticalAlignment = VerticalAlignment.Bottom;
            logo.Margin = new Thickness(0, 0, 0, 10);
            var row = K.Columns("*,Auto", v, logo);
            row.ColumnSpacing = 36;
            row.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 40);
            g.Children.Add(row);
            return g;
        }, Reactive.On(store, nameof(IPTVStore.Guide), nameof(IPTVStore.Favorites)));
    }

    // MARK: pays

    static FrameworkElement CountryBar()
    {
        var store = IPTVStore.Shared;
        var h = K.H(8, Chip("🌐", "Tous", store.Channels.Count, store.Country == null, false, () => store.Country = null),
            new Rectangle { Width = 1, Height = 18, Fill = Theme.White(0.2), Margin = new Thickness(2, 0, 2, 0) });
        foreach (var c in store.ChannelCountries)
        {
            var code = c.Code;
            var pinned = store.FavoriteCountries.Contains(code);
            var chip = Chip(c.Flag, c.Label, c.Count, store.Country == code, pinned, () => store.Country = code);
            chip.Tip("Clic droit : épingler ce pays en tête");
            chip.Menu(() =>
            {
                var m = new MenuFlyout();
                m.Items.Add(KCards.Item(pinned ? "Ne plus épingler en tête" : "Épingler en tête", () => store.ToggleFavoriteCountry(code)));
                return m;
            });
            h.Children.Add(chip);
        }
        h.Padding = new Thickness(Theme.Margin, 0, Theme.Margin, 0);
        h.VerticalAlignment = VerticalAlignment.Center;
        return new ScrollViewer
        {
            Content = h, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    static Button Chip(string flag, string label, int count, bool selected, bool pinned, Action action)
    {
        var fg = selected ? Theme.Black(1) : Theme.White(1);
        var content = K.H(6, pinned ? Icons.Make(Icons.Pin, 9, fg).Also(i => i.Opacity = 0.7) : null, K.Text(flag, 14),
            K.Text(label, 13, selected ? FontWeights.SemiBold : FontWeights.Medium, fg, lines: 1),
            K.Text(count.ToString("N0", Format.Fr), 11, FontWeights.Medium, fg).Also(t => t.Opacity = 0.55));
        content.VerticalAlignment = VerticalAlignment.Center;
        var b = K.Plain(K.Box(content, selected ? Theme.White(0.92) : Theme.White(0.08), 100, new Thickness(12, 7, 12, 7)), action);
        return b;
    }
}

/// Le guide façon télé : une ligne par chaîne, trois heures à partir de maintenant ; le programme en cours ressort,
/// un clic lance la chaîne. Les lignes sont virtualisées : le programme n'est demandé que pour celles affichées.
sealed class LiveGuide : StackPanel
{
    const double Hours = 3, PerMinute = 4.5, NameWidth = 190, RowHeight = 46;
    static double Width3h => Hours * 60 * PerMinute;
    readonly DateTimeOffset start;

    public LiveGuide(List<IPTVEntry> channels)
    {
        var now = DateTimeOffset.Now;
        start = now.AddSeconds(-(now.ToUnixTimeSeconds() % 1800));   // la demi-heure en cours
        Padding = new Thickness(Theme.Margin, 0, Theme.Margin, 0);

        var header = new Canvas { Width = Width3h, Height = 20 };
        for (var i = 0; i < Hours * 2; i++)
        {
            var t = K.Text(start.AddMinutes(i * 30).ToLocalTime().ToString("HH:mm"), 12, FontWeights.SemiBold, Theme.Secondary);
            Canvas.SetLeft(t, i * 30 * PerMinute);
            header.Children.Add(t);
        }
        Children.Add(K.H(0, new Border { Width = NameWidth + 4 }, header).Pad(0, 0, 0, 8));

        var rows = channels.Take(300).ToList();
        var repeater = new ItemsRepeater
        {
            ItemsSource = rows, ItemTemplate = new RowFactory(this),
            Layout = new StackLayout { Spacing = 4 },
        };
        Children.Add(repeater);
        if (channels.Count > 300)
            Children.Add(K.Text("Les 300 premières chaînes de la sélection ; choisis un pays ou un groupe pour voir les autres.", 12, null, Theme.Secondary).Pad(0, 10, 0, 0));
    }

    double X(DateTimeOffset d) => Math.Max(0, (d - start).TotalMinutes) * PerMinute;

    UIElement Row(IPTVEntry c)
    {
        var store = IPTVStore.Shared;
        _ = store.LoadShortEPG(c);
        return new Reactive(() =>
        {
            var list = store.Programs(c, start, start.AddHours(Hours));
            var now = DateTimeOffset.Now;
            var name = K.Columns("Auto,*", KCards.ChannelLogo(c.Logo, c.Name, collapsed: new Windows.Foundation.Size(44, 28)),
                K.Text(c.Name, 13, FontWeights.SemiBold, lines: 1).Pad(10, 0, 0, 0).Also(t => t.VerticalAlignment = VerticalAlignment.Center));
            var nameBox = K.Box(name, Theme.White(0.06), 8, new Thickness(8, 0, 8, 0));
            nameBox.Width = NameWidth;
            nameBox.Height = RowHeight;
            var left = KCards.Card(nameBox, () => PlayerSession.PlayLive(c));
            left.Margin = new Thickness(0, 0, 4, 0);

            var lane = new Canvas { Width = Width3h, Height = RowHeight, Clip = new RectangleGeometry { Rect = new(0, 0, Width3h, RowHeight + 4) } };
            if (list.Count == 0)
            {
                var empty = K.Box(K.Text(!store.HasShortEPG(c) && c.TvgId == null ? "Programme non fourni pour cette chaîne" : "Programme non fourni",
                    12, null, Theme.White(0.35)).Also(t => t.VerticalAlignment = VerticalAlignment.Center), Theme.White(0.03), 8, new Thickness(10, 0, 10, 0));
                empty.Width = Width3h;
                empty.Height = RowHeight;
                lane.Children.Add(empty);
            }
            foreach (var p in list)
            {
                double x0 = X(p.Start), x1 = Math.Min(X(p.Stop), Width3h);
                var current = p.Start <= now && now < p.Stop;
                var text = K.V(2, K.Text(p.Title, 12, current ? FontWeights.Bold : FontWeights.SemiBold, lines: 1),
                    K.Text($"{p.Start.ToLocalTime():HH:mm} – {p.Stop.ToLocalTime():HH:mm}", 10, null, Theme.Secondary));
                text.VerticalAlignment = VerticalAlignment.Center;
                var cell = K.Box(text, current ? new SolidColorBrush(Theme.Accent) { Opacity = 0.35 } : Theme.White(0.08), 8,
                    new Thickness(8, 0, 8, 0), current ? Theme.AccentBrush : null);
                if (current) cell.BorderThickness = new Thickness(1);
                cell.Width = Math.Max(8, x1 - x0 - 3);
                cell.Height = RowHeight;
                var b = KCards.Card(cell, () => PlayerSession.PlayLive(c));
                b.Tip(p.Detail ?? p.Title);
                Canvas.SetLeft(b, x0);
                lane.Children.Add(b);
            }
            // l'heure qu'il est
            var line = new Rectangle { Width = 2, Height = RowHeight + 4, Fill = Theme.AccentBrush, IsHitTestVisible = false };
            Canvas.SetLeft(line, X(now));
            Canvas.SetTop(line, -2);
            lane.Children.Add(line);
            return K.H(0, left, lane);
        }, Reactive.On(store, nameof(IPTVStore.Guide)));
    }

    sealed class RowFactory(LiveGuide guide) : IElementFactory
    {
        public UIElement GetElement(ElementFactoryGetArgs args) => args.Data is IPTVEntry c ? guide.Row(c) : new Border();
        public void RecycleElement(ElementFactoryRecycleArgs args) { }
    }
}
