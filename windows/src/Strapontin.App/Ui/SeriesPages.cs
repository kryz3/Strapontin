using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Strapontin.App.Ui;

/// La fiche d'une série (qu'on l'ait ou non) et celle d'un épisode (SeriesView.swift, EpisodeView.swift).
static partial class Pages
{
    static (INotifyPropertyChanged, string[])[] SeriesSources(SeriesModel s) =>
    [
        Reactive.On(s), Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items)),
        Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Entries), nameof(DownloadsModel.Torrents)),
        Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Sending), nameof(TrackerModel.GrabErrors), nameof(TrackerModel.Follows)),
        Reactive.On(IPTVStore.Shared, nameof(IPTVStore.Episodes), nameof(IPTVStore.Progress), nameof(IPTVStore.VodLookup)),
    ];

    /// Une seule page, pour que rien ne saute quand le premier épisode arrive : en-tête, saisons, tous les épisodes
    /// avec leur état, saisons complètes, distribution.
    public static FrameworkElement SeriesFiche(int tmdbId)
    {
        var series = SeriesModel.Of(tmdbId);
        var store = LibraryStore.Shared;
        var host = new Switcher(() =>
        {
            if ((series.Media ?? store.Item(series.Key)?.Media) != null) return "ok";
            return series.LoadFailed != null ? "failed" : "loading";
        }, s => s switch
        {
            "ok" => SeriesBody(series),
            "failed" => FicheUi.Failed(series.LoadFailed ?? ""),
            _ => K.Spinner(28).Pad(0, 200, 0, 0),
        }, Reactive.On(series, nameof(SeriesModel.Media), nameof(SeriesModel.LoadFailed)), Reactive.On(store, nameof(LibraryStore.Items)));
        var page = Scroll(host);
        page.Background = Theme.Brush(Theme.Background);
        async Task LoadStreams()
        {
            await UiThread.Switch();
            if ((series.Media ?? store.Item(series.Key)?.Media) is { } m)
                await SeriesStreams.Of(tmdbId).Load(tmdbId, [m.Title, m.OriginalTitle ?? ""], m.Year);
        }
        page.Loaded += async (_, _) =>
        {
            await series.Load();
            await LoadStreams();
        };
        // fiche ouverte pendant le chargement de l'index IPTV (au lancement) : la série est cherchée quand il arrive
        var vodCount = IPTVStore.Shared.VodLookup.Count;
        void OnIptv(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(IPTVStore.VodLookup) || IPTVStore.Shared.VodLookup.Count == vodCount) return;
            vodCount = IPTVStore.Shared.VodLookup.Count;
            _ = LoadStreams();
        }
        page.Loaded += (_, _) => IPTVStore.Shared.PropertyChanged += OnIptv;
        page.Unloaded += (_, _) => IPTVStore.Shared.PropertyChanged -= OnIptv;
        return page;
    }

    static FrameworkElement SeriesBody(SeriesModel series)
    {
        var store = LibraryStore.Shared;
        var tracker = TrackerModel.Shared;
        Media M() => series.Media ?? store.Item(series.Key)!.Media!;
        var m0 = M();
        var lastSeason = -1;
        var head = new Reactive(() =>
        {
            var m = M();
            var item = store.Item(series.Key);
            var snap = series.Snap(series.Selected ?? 1);
            var buttons = item != null ? LibraryItemButtons(item) : NotOwnedActions(series, m, snap);
            return K.V(14,
                KCards.LogoOrTitle(m.LogoPath, m.Title, 480, 160, 52),
                item != null ? KCards.MetaLine(item) : FicheUi.PreviewMeta(m),
                FicheUi.Tagline(m.Tagline),
                FicheUi.Overview(m.Overview),
                buttons.Pad(0, 8, 0, 0),
                FicheUi.TitleChoiceSummary(m.Key, MediaKind.Tv),
                FicheUi.Warning(tracker.GrabErrors.GetValueOrDefault(series.Key) is { } e ? $"Téléchargement impossible : {e}" : null));
        }, SeriesSources(series));
        var backdrop = m0.BackdropPath == null ? null : store.Item(series.Key) != null ? Images.Backdrop(m0) : TMDbClient.ImageUrl(m0.BackdropPath, "w1280");

        var episodes = new Reactive(() =>
        {
            var season = series.Selected ?? 1;
            if (season != lastSeason) { lastSeason = season; series.Show(season); }
            return EpisodeList(series, M(), store.Item(series.Key), series.Snap(season));
        }, SeriesSources(series));
        var others = new Reactive(() =>
        {
            if (store.Item(series.Key) is not { } item) return null;
            var list = item.Files.Where(f => f.Season == null || f.Episode == null).ToList();
            return list.Count == 0 ? null : KCards.Shelf("Autres fichiers", list.Select(f => (UIElement)EpisodeCard(item, f)));
        }, Reactive.On(store, nameof(LibraryStore.Items)));
        var packs = new Reactive(() => tracker.Configured ? Packs(series, M(), series.Snap(series.Selected ?? 1)) : null, SeriesSources(series));
        PacksAnchor[series.TmdbId] = packs;
        packs.Unloaded += (_, _) => { if (PacksAnchor.GetValueOrDefault(series.TmdbId) == packs) PacksAnchor.Remove(series.TmdbId); };

        var v = K.V(44, FicheUi.Hero(backdrop, head), KCards.DownloadPanel(series.Key, showFinished: false), episodes, others, packs,
            m0.Cast is { Count: > 0 } cast ? FicheUi.CastRow(cast) : null, HomeRowsUi.SimilarShelf(MediaKind.Tv, m0.TmdbId));
        v.Padding = new Thickness(0, 0, 0, 60);
        return v;
    }

    /// L'épisode à lancer sans fichier : celui d'« À suivre » s'il y en a un, sinon le premier disponible en streaming.
    static TitleKey? PlayableEpisode(Media m)
    {
        if (ContinueWatching.Entries(MediaKind.Tv).FirstOrDefault(e => e.Key.MediaKey == m.Key) is { } c) return c.Key;
        if (SeriesStreams.Of(m.TmdbId).Ref is not { } r || !IPTVStore.Shared.Episodes.TryGetValue(r.Id, out var eps)) return null;
        var first = eps.Where(e => e.Season > 0).OrderBy(e => e.Season).ThenBy(e => e.Episode).FirstOrDefault();
        return first == null ? null : new TitleKey(MediaKind.Tv, m.TmdbId, new EpisodeKey(first.Season, first.Episode));
    }

    static FrameworkElement NotOwnedActions(SeriesModel series, Media m, SeriesModel.Snapshot snap)
    {
        var tracker = TrackerModel.Shared;
        var h = K.H(12);
        // une série regardable en streaming : Lecture d'abord, comme pour un film (l'épisode à suivre, sinon le premier)
        var next = PlayableEpisode(m);
        if (next is { } k) h.Children.Add(FicheUi.PlaySourceButton(k, m.Title, [m.Title, m.OriginalTitle ?? ""], m.Year));
        else if (FicheUi.CatalogLoadingPill() is { } loading) h.Children.Add(loading);
        h.Children.Add(FicheUi.MyListButton(m));
        if (DownloadsModel.Shared.Entry(series.Key) is { IsDone: false } e)
            h.Children.Add(FicheUi.DownloadPill(e.Progress, string.Join(" · ", new[] { e.SeasonLabel, e.StatusLine() }.Where(s => s.Length > 0))));
        else if (tracker.Pending.Contains(series.Key)) h.Children.Add(FicheUi.DownloadPill(null, "Envoi au téléchargement…"));
        if (!tracker.Configured && next == null)
            h.Children.Add(KCards.SmallPill("Configurer les téléchargements", Icons.Settings, false, () => Nav.Shared.OpenRoot("settings:indexer")));
        else if (tracker.Configured && next == null)
        {
            // rien à lire : télécharger la saison est l'action principale de la fiche ; sinon, elle est dans la barre de saison
            if (series.LoadingReleases.Contains(snap.Season) && !series.Releases.ContainsKey(snap.Season))
                h.Children.Add(K.Spinner(16).Align(HorizontalAlignment.Left, VerticalAlignment.Center));
            foreach (var b in SeasonActions(series, snap, prominent: true)) h.Children.Add(b);
        }
        h.Children.Add(FicheUi.More(() =>
        {
            var menu = new MenuFlyout();
            menu.Items.Add(FicheUi.TitleChoiceMenu(m.Key, MediaKind.Tv));
            if (m.ImdbId is { } imdb) menu.Items.Add(KCards.Item("Voir sur IMDb", () => Shell.Open($"https://www.imdb.com/title/{imdb}/")));
            return menu;
        }));
        return h;
    }

    /// « Télécharger la saison » et « Télécharger les N épisodes manquants », dans l'ordre qui convient.
    static List<FrameworkElement> SeasonActions(SeriesModel series, SeriesModel.Snapshot snap, bool prominent)
    {
        var outp = new List<FrameworkElement>();
        void Pack(bool first)
        {
            if (!snap.Plan.OfferPack) return;
            outp.Add(Button(snap.Season == 0 ? "Télécharger les spéciaux" : $"Télécharger la saison {snap.Season}", first,
                snap.Packs.FirstOrDefault(p => p.Score != null)?.Item.ReleaseName ?? "", () => series.DownloadSeason(snap.Season)));
        }
        void Missing(bool first)
        {
            if (snap.Plan.Missing.Count == 0) return;
            var n = snap.Plan.Missing.Count;
            outp.Add(Button(n > 1 ? $"Télécharger les {n} épisodes manquants" : $"Télécharger l'épisode {snap.Plan.Missing[0]}", first,
                "Épisodes " + string.Join(", ", snap.Plan.Missing), () => series.DownloadMissing(snap.Season)));
        }
        FrameworkElement Button(string title, bool first, string tip, Action a) => prominent && first
            ? KCards.PlayPill(title, a, Icons.Download).Tip(tip)
            : KCards.SmallPill(title, Icons.Download, first, a).Tip(tip);
        if (snap.Plan.MissingFirst) { Missing(true); Pack(false); }
        else { Pack(true); Missing(!snap.Plan.OfferPack); }
        return outp;
    }

    /// Épisodes déjà diffusés d'une saison (ceux qu'on peut avoir vus).
    static List<int> Aired(SeriesModel series, int season)
    {
        var today = SeriesModel.Today();
        var infos = series.Episodes.GetValueOrDefault(season) ?? [];
        var own = series.Files.Where(f => f.Season == season).Select(f => f.Episode).OfType<int>().ToHashSet();
        return [.. infos.Keys.Union(own).Where(e => own.Contains(e) || infos.GetValueOrDefault(e)?.AirDate is { Length: > 0 } d && string.CompareOrdinal(d, today) <= 0).Order()];
    }

    static string SeasonName(int s) => s == 0 ? "les épisodes spéciaux" : $"la saison {s}";

    /// « Marquer la saison comme vue » : les épisodes déjà sortis de la saison.
    static MenuFlyoutItem SeasonWatchItem(SeriesModel series, int season, HashSet<EpisodeKey> watched)
    {
        var list = Aired(series, season);
        var seen = list.Count > 0 && list.All(e => watched.Contains(new EpisodeKey(season, e)));
        var item = KCards.Item(seen ? $"Marquer {SeasonName(season)} comme non vue" : $"Marquer {SeasonName(season)} comme vue",
                               () => Watch.SetSeasonWatched(series.TmdbId, season, list, !seen));
        item.IsEnabled = list.Count > 0;
        return item;
    }

    /// Les versions des saisons complètes : ouvertes ou non (par série, le temps de la session), et la section elle-même.
    static readonly Dictionary<int, bool> PacksOpen = [];
    static readonly Dictionary<int, FrameworkElement> PacksAnchor = [];

    static void ShowPacks(SeriesModel series)
    {
        PacksOpen[series.TmdbId] = true;
        series.Touch();
        if (PacksAnchor.GetValueOrDefault(series.TmdbId) is { } a)
            UiThread.After(TimeSpan.FromMilliseconds(150), () => a.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = true }));
    }

    static bool Streamable(SeriesModel series) => SeriesStreams.Of(series.TmdbId).Ref != null;

    static FrameworkElement EpisodeList(SeriesModel series, Media m, LibraryItem? item, SeriesModel.Snapshot snap)
    {
        var tracker = TrackerModel.Shared;
        var watched = Watch.WatchedEpisodes(series.TmdbId);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 26, Padding = new Thickness(Theme.Margin, 0, Theme.Margin, 0) };
        FrameworkElement? selectedTab = null;
        foreach (var s in series.Seasons)
        {
            var on = s == snap.Season;
            // un onglet de saison : son nom, et ce qu'on en a vu (trait sous le nom, coche quand elle est finie)
            var aired = Aired(series, s);
            var seen = aired.Count(e => watched.Contains(new EpisodeKey(s, e)));
            var done = aired.Count > 0 && seen == aired.Count;
            var name = K.H(6, K.Text(s == 0 ? "Épisodes spéciaux" : $"Saison {s}", 18, FontWeights.Bold, Theme.White(on ? 1 : 0.4)),
                           done ? Icons.Make(Icons.Check, 13, Theme.White(on ? 1 : 0.4)).Also(x => x.VerticalAlignment = VerticalAlignment.Center) : null);
            var track = new Grid { Height = 3, Opacity = seen > 0 || on ? 1 : 0 };
            track.Children.Add(K.Box(null, Theme.White(on ? 0.16 : 0.08), 2));
            var fill = K.Box(null, new SolidColorBrush(Theme.AccentText) { Opacity = on ? 1 : 0.55 }, 2);
            fill.HorizontalAlignment = HorizontalAlignment.Left;
            track.Children.Add(fill);
            track.SizeChanged += (_, e) => fill.Width = aired.Count == 0 ? 0 : e.NewSize.Width * seen / aired.Count;
            var b = KCards.Card(K.V(7, name, track), () => series.Selected = s);
            b.CornerRadius = new CornerRadius(4);
            if (aired.Count > 0) b.Tip($"{seen} sur {aired.Count} épisodes vus");
            var season = s;
            b.Menu(() => { var menu = new MenuFlyout(); menu.Items.Add(SeasonWatchItem(series, season, watched)); return menu; });
            tabs.Children.Add(b);
            if (on) selectedTab = b;
        }
        var tabScroll = new ScrollViewer
        {
            Content = tabs, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
        };
        // beaucoup de saisons : celle qu'on regarde reste visible
        if (selectedTab != null && series.Seasons.Count > 8)
            selectedTab.Loaded += (_, _) => selectedTab.StartBringIntoView(new BringIntoViewOptions { HorizontalAlignmentRatio = 0.5, AnimationDesired = false });
        var v = K.V(16, tabScroll, SeasonBar(series, m, item, snap, watched));
        // en streaming, l'échec de la recherche de téléchargements ne gêne pas : il est dit, discrètement, dans « Saison N complète »
        if (!Streamable(series) && item == null && PlayableEpisode(m) == null && series.ReleaseErrors.GetValueOrDefault(snap.Season) is { } err)
            v.Children.Add(K.H(10, FicheUi.Warning($"Recherche des versions : {err}"), K.Link("Réessayer", () => series.Show(snap.Season), 13)).Pad(Theme.Margin, 0, Theme.Margin, 0));
        if (snap.Numbers.Count == 0)
        {
            if (!series.Episodes.ContainsKey(snap.Season) || series.LoadingEpisodes.Contains(snap.Season))
                v.Children.Add(K.Spinner(16).Align(HorizontalAlignment.Left, VerticalAlignment.Top).Pad(Theme.Margin, 0, Theme.Margin, 0));
            else
                v.Children.Add(K.H(10, K.Text("Pas d'épisodes connus pour cette saison.", 13, null, Theme.Secondary),
                    K.Link("Réessayer", () => series.ReloadEpisodes(snap.Season), 13)).Pad(Theme.Margin, 0, Theme.Margin, 0));
        }
        var rows = K.V(4);
        foreach (var e in snap.Numbers) rows.Children.Add(EpisodeRow(series, m, snap, e));
        rows.Margin = new Thickness(Theme.Margin - 12, 0, Theme.Margin - 12, 0);
        v.Children.Add(rows);
        return v;
    }

    /// Sous les onglets : où on en est dans la saison, et tout ce qu'on peut faire d'elle.
    static FrameworkElement SeasonBar(SeriesModel series, Media m, LibraryItem? item, SeriesModel.Snapshot snap, HashSet<EpisodeKey> watched)
    {
        var tracker = TrackerModel.Shared;
        var list = Aired(series, snap.Season);
        var seen = list.Count(e => watched.Contains(new EpisodeKey(snap.Season, e)));
        var coming = snap.Numbers.Count - list.Count;
        var done = list.Count > 0 && seen == list.Count;
        // l'en-tête porte déjà « Télécharger la saison » quand c'est la seule chose à faire
        var heroHasActions = item == null && PlayableEpisode(m) == null;
        var left = K.H(12);
        if (snap.Numbers.Count > 0)
        {
            var n = snap.Numbers.Count;
            var parts = new[] { $"{n} épisode{(n > 1 ? "s" : "")}", seen == 0 ? null : done ? "tous vus" : $"{seen} vu{(seen > 1 ? "s" : "")}",
                                coming > 0 ? $"{coming} à venir" : null }.OfType<string>();
            left.Children.Add(K.Text(string.Join(" · ", parts), 13, FontWeights.Medium, Theme.Secondary).Also(x => x.VerticalAlignment = VerticalAlignment.Center));
            var mark = KCards.SmallPill(done ? "Vue" : "Marquer comme vue", Icons.Check, false,
                () => Watch.SetSeasonWatched(series.TmdbId, snap.Season, list, !done))
                .Tip(done ? "Saison vue : cliquer pour la marquer comme non vue" : $"Marquer les {list.Count} épisodes diffusés comme vus");
            mark.IsEnabled = list.Count > 0;
            left.Children.Add(mark);
        }
        if (tracker.Configured && !heroHasActions)
        {
            foreach (var b in SeasonActions(series, snap, false)) left.Children.Add(b);
            // des saisons complètes, mais aucune ne suit les préférences : on les montre plutôt que rien
            if (!snap.Plan.OfferPack && !snap.Busy && snap.Packs.Count > 0 && snap.Plan.Missing.Count == 0)
                left.Children.Add(KCards.SmallPill("Télécharger la saison…", Icons.Download, false, () => ShowPacks(series))
                    .Tip($"{snap.Packs.Count} versions trouvées, aucune ne suit tes préférences (langue, qualité, taille) : choisis-en une"));
            if (series.ReleaseErrors.GetValueOrDefault(snap.Season) is { } e)
                left.Children.Add(K.H(6, Icons.Make(Icons.Warning, 12, FicheUi.Orange), K.Text("Versions introuvables", 12, null, Theme.Secondary),
                    K.Link("Réessayer", () => series.Show(snap.Season), 12)).Also(x => x.VerticalAlignment = VerticalAlignment.Center).Tip(e));
            if (series.LoadingReleases.Contains(snap.Season) && !series.Releases.ContainsKey(snap.Season))
                left.Children.Add(K.H(6, K.Spinner(14), K.Text("Recherche des versions…", 12, null, Theme.Secondary)).Also(x => x.VerticalAlignment = VerticalAlignment.Center));
        }
        var more = FicheUi.More(() =>
        {
            var menu = new MenuFlyout();
            menu.Items.Add(SeasonWatchItem(series, snap.Season, watched));
            if (tracker.Configured)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(KCards.Item("Choisir la version de la saison complète…", () => ShowPacks(series)));
                menu.Items.Add(KCards.Item("Relancer la recherche des versions", () => series.Show(snap.Season)));
            }
            return menu;
        }, $"Autres actions sur {SeasonName(snap.Season)}");
        var scroll = new ScrollViewer
        {
            Content = left, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
        };
        var row = K.Columns("*,Auto", scroll, more.Pad(12, 0, 0, 0));
        row.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 0);
        return row;
    }

    /// Une ligne d'épisode : le clic ouvre sa fiche, le bouton de droite fait l'action de son état.
    static FrameworkElement EpisodeRow(SeriesModel series, Media media, SeriesModel.Snapshot snap, int episode)
    {
        var status = snap.Statuses.GetValueOrDefault(episode) ?? new EpisodeStatus.Unknown();
        var key = new TitleKey(MediaKind.Tv, series.TmdbId, new EpisodeKey(snap.Season, episode));
        var point = Watch.Point(key);
        var file = snap.Files.GetValueOrDefault(episode);
        var info = series.Info(snap.Season, episode);
        var link = EpisodeLink.Value(series.TmdbId, snap.Season, episode);
        var titles = new[] { media.Title, media.OriginalTitle ?? "" };

        // vignette
        var still = info?.StillPath ?? file?.StillPath;
        var pic = new Microsoft.UI.Xaml.Controls.Grid { Width = 224, Height = 126, Background = new SolidColorBrush(KCards.Gray(0.15)) };
        if (still != null) pic.Children.Add(Images.View(TMDbClient.ImageUrl(still, "w780"), decodeWidth: 448));
        else if (media.BackdropPath != null) pic.Children.Add(Images.View(TMDbClient.ImageUrl(media.BackdropPath, "w780"), decodeWidth: 448).Also(i => i.Opacity = 0.35));
        if (status is EpisodeStatus.Downloading d)
        {
            var shade = new Grid { Background = Theme.Black(0.45) };
            var center = K.V(6, KCards.ProgressRing(d.Progress, d.Phase, 40).Also(x => x.HorizontalAlignment = HorizontalAlignment.Center),
                K.Text(d.Phase == DownloadPhase.Downloading ? $"{(int)(d.Progress * 100)} %" : d.Phase.Label(), 11, FontWeights.SemiBold).Also(x => x.HorizontalAlignment = HorizontalAlignment.Center));
            center.VerticalAlignment = VerticalAlignment.Center;
            shade.Children.Add(center);
            pic.Children.Add(shade);
        }
        // ce qu'on a regardé : trait rouge au ras du bas, comme partout ailleurs (le téléchargement, lui, est un anneau)
        if (point is { InProgress: true } w) pic.Children.Add(WatchProgressBar(w.Fraction));
        if (point?.Watched == true) pic.Children.Add(KCards.WatchedCheck(17).Also(c => c.Margin = new Thickness(7)));
        var thumb = new Border { CornerRadius = new CornerRadius(10), Child = pic };

        var meta = EpisodeText.Meta(info);
        var overview = info?.Overview ?? file?.EpisodeOverview ?? "";
        var text = K.V(5,
            K.Caps($"ÉPISODE {episode}", 10, Theme.Secondary),
            K.Text(EpisodeText.Title(info, file, episode), 15, FontWeights.SemiBold, lines: 1),
            meta.Length > 0 ? K.Text(meta, 11, FontWeights.Medium, Theme.Secondary) : null,
            overview.Length > 0 ? K.Text(overview, 12, null, Theme.Secondary, lines: 2).Also(t => t.MaxWidth = 620) : null);
        text.VerticalAlignment = VerticalAlignment.Center;
        var open = KCards.Card(K.Columns("Auto,*", thumb, text.Pad(18, 0, 12, 0)), () => Nav.Shared.Open(link));

        // une seule action principale : lire si on peut, sinon télécharger ; le téléchargement d'un épisode qu'on peut
        // déjà lire est un petit bouton rond à côté
        var streamable = SeriesStreams.Of(series.TmdbId).Episode(snap.Season, episode) != null;
        var playable = status is EpisodeStatus.Owned || streamable;
        var right = K.H(10);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.VerticalAlignment = VerticalAlignment.Center;
        if (playable)
        {
            if (DownloadControl(series, snap, episode, status) is { } dl) right.Children.Add(dl);
            right.Children.Add(FicheUi.PlaySourceButton(key, media.Title, titles, media.Year, compact: true));
        }
        else right.Children.Add(Trailing(series, media, snap, episode, status, key, link, streamable));
        var row = K.Columns("*,250", open, right.Pad(18, 0, 0, 0));
        var box = K.Box(row, null, 14, new Thickness(12));
        box.Background = Theme.White(0);
        box.PointerEntered += (_, _) => box.Background = Theme.White(0.07);
        box.PointerExited += (_, _) => box.Background = Theme.White(0);
        box.Menu(() =>
        {
            var m = new MenuFlyout();
            var sources = Sources.Now(key, titles, media.Year);
            if (sources.Count > 0)
            {
                m.Items.Add(new MenuFlyoutItem { Text = "Lire depuis", IsEnabled = false });
                foreach (var o in sources) m.Items.Add(KCards.Item(o.Label, () => Sources.Play(o, key, media.Title)));
                m.Items.Add(new MenuFlyoutSeparator());
            }
            var seen = Watch.Point(key)?.Watched == true;
            m.Items.Add(KCards.Item(seen ? "Marquer comme non vu" : "Marquer comme vu", () => Watch.SetWatched(key, !seen)));
            if (status is EpisodeStatus.Available && series.Recommended(episode, snap) != null)
            {
                m.Items.Add(new MenuFlyoutSeparator());
                m.Items.Add(KCards.Item("Télécharger cet épisode", () => series.DownloadEpisode(snap.Season, episode)));
            }
            return m;
        });
        return box;
    }

    /// Progression de lecture d'une vignette : trait rouge au ras du bas.
    static FrameworkElement WatchProgressBar(double fraction)
    {
        var g = new Grid { Height = 4, VerticalAlignment = VerticalAlignment.Bottom };
        g.Children.Add(new Border { Background = Theme.White(0.28) });
        var bar = new Border { Background = new SolidColorBrush(Theme.AccentText), HorizontalAlignment = HorizontalAlignment.Left };
        g.SizeChanged += (_, e) => bar.Width = e.NewSize.Width * Math.Clamp(fraction, 0.03, 1);
        g.Children.Add(bar);
        return g;
    }

    /// À côté de « Lire » : télécharger aussi l'épisode, ou où en est son téléchargement.
    static FrameworkElement? DownloadControl(SeriesModel series, SeriesModel.Snapshot snap, int episode, EpisodeStatus status)
    {
        switch (status)
        {
            case EpisodeStatus.Downloading(var hash, var p, var phase, var inPack):
            {
                var stopped = phase is DownloadPhase.Paused or DownloadPhase.Error;
                var ring = KCards.Card(KCards.ProgressRing(p, phase, 30), () =>
                {
                    if (stopped) DownloadsModel.Shared.Resume([hash]); else DownloadsModel.Shared.Pause([hash]);
                });
                ring.CornerRadius = new CornerRadius(15);
                return ring.Tip((phase == DownloadPhase.Downloading ? $"Téléchargement : {(int)(p * 100)} %" : phase.Label()) + (inPack ? " (avec la saison)" : "")
                                + (stopped ? " · cliquer pour reprendre" : " · cliquer pour mettre en pause"));
            }
            case EpisodeStatus.Sending:
                return K.Spinner(16).Tip("Envoi au téléchargement…");
            case EpisodeStatus.Arriving:
                return K.Spinner(16).Tip("Ajout à la bibliothèque…");
            case EpisodeStatus.Available(var n) when series.Recommended(episode, snap) != null:
            {
                var b = K.GlassCircle(Icons.Download, 30, () => series.DownloadEpisode(snap.Season, episode), 12);
                return b.Tip($"Télécharger cet épisode (version recommandée parmi {n}) ; clic sur la ligne pour choisir une autre version");
            }
            default:
                return null;
        }
    }

    static UIElement Trailing(SeriesModel series, Media media, SeriesModel.Snapshot snap, int episode, EpisodeStatus status, TitleKey key, string link,
                              bool streamable = false)
    {
        var tracker = TrackerModel.Shared;
        UIElement Quiet(string s, bool busy = false)
        {
            var t = K.Text(s, 12, null, Theme.Secondary, wrap: true);
            t.TextAlignment = TextAlignment.Right;
            var h = K.H(8, busy ? K.Spinner(14) : null, t);
            h.HorizontalAlignment = HorizontalAlignment.Right;
            return h;
        }
        switch (status)
        {
            case EpisodeStatus.Owned:
                return FicheUi.PlaySourceButton(key, media.Title, [media.Title, media.OriginalTitle ?? ""], media.Year, compact: true)
                    .Also(x => x.HorizontalAlignment = HorizontalAlignment.Right);
            case EpisodeStatus.Sending: return Quiet("Envoi…", true);
            case EpisodeStatus.Arriving: return Quiet("Ajout à la bibliothèque…", true);
            case EpisodeStatus.Downloading(var hash, var p, var phase, var inPack):
            {
                var stopped = phase is DownloadPhase.Paused or DownloadPhase.Error;
                var pct = K.Text(phase == DownloadPhase.Downloading ? $"{(int)(p * 100)} %" : phase.Label(), 13, FontWeights.SemiBold,
                    phase == DownloadPhase.Error ? new SolidColorBrush(DownloadPhase.Error.Tint()) : Theme.White(1));
                pct.HorizontalAlignment = HorizontalAlignment.Right;
                var ring = KCards.Card(KCards.ProgressRing(p, phase), () =>
                {
                    if (stopped) DownloadsModel.Shared.Resume([hash]); else DownloadsModel.Shared.Pause([hash]);
                }).Tip(stopped ? "Reprendre" : "Mettre en pause");
                ring.CornerRadius = new CornerRadius(17);
                var labels = K.V(3, pct, inPack ? K.Text("avec la saison", 11, null, Theme.Secondary).Align(HorizontalAlignment.Right, VerticalAlignment.Top) : null);
                labels.VerticalAlignment = VerticalAlignment.Center;
                return K.H(10, labels, ring).Also(h => h.HorizontalAlignment = HorizontalAlignment.Right);
            }
            case EpisodeStatus.Available(var n):
            {
                var v = K.V(6);
                v.HorizontalAlignment = HorizontalAlignment.Right;
                var rec = series.Recommended(episode, snap);
                if (rec != null)
                    v.Children.Add(KCards.SmallPill("Télécharger", Icons.Download, false, () => series.DownloadEpisode(snap.Season, episode))
                        .Tip("La version recommandée").Also(b => b.HorizontalAlignment = HorizontalAlignment.Right));
                var l = K.Link(rec == null ? $"Choisir parmi {n} version{(n > 1 ? "s" : "")}" : $"{n} version{(n > 1 ? "s" : "")}", () => Nav.Shared.Open(link), 11);
                l.Foreground = Theme.Secondary;
                l.HorizontalAlignment = HorizontalAlignment.Right;
                v.Children.Add(l.Tip("Choisir une version"));
                return v;
            }
            case EpisodeStatus.InSeasonPack: return Quiet("Seulement en saison complète");
            case EpisodeStatus.Upcoming:
                return Quiet(Format.Date(series.Info(snap.Season, episode)?.AirDate) is { } date ? $"Diffusion le {date}" : "Pas encore diffusé");
            case EpisodeStatus.Unavailable: return Quiet("Rien à télécharger");
            default:
                // regardable en streaming : la recherche de téléchargement (ratée ou en cours) n'a pas à occuper la place
                if (streamable) return Quiet("");
                // catalogue IPTV pas encore chargé (lancement) : le bouton de streaming peut encore venir
                if (IPTVStore.Shared.Configured && IPTVStore.Shared.VodLookup.Count == 0) return Quiet("Catalogue en chargement…", true);
                if (!tracker.Configured) return Quiet("");
                return series.ReleaseErrors.ContainsKey(snap.Season) ? Quiet("Non vérifié") : Quiet("", true);
        }
    }

    // MARK: saisons complètes

    static FrameworkElement Packs(SeriesModel series, Media m, SeriesModel.Snapshot snap)
    {
        var tracker = TrackerModel.Shared;
        var streamable = Streamable(series);
        // repliée par défaut quand la série se regarde en streaming
        var open = PacksOpen.TryGetValue(series.TmdbId, out var o) ? o : !streamable;
        var title = snap.Season == 0 ? "Spéciaux au complet : versions" : $"Saison {snap.Season} complète : versions";
        UIElement titleView = K.Text(title, 21, FontWeights.Bold);
        if (streamable || PacksOpen.ContainsKey(series.TmdbId))
        {
            var b = KCards.Card(K.H(10, Icons.Make(open ? Icons.Down : Icons.Chevron, 14).Also(x => x.VerticalAlignment = VerticalAlignment.Center),
                                    K.Text(title, 21, FontWeights.Bold)), () => { PacksOpen[series.TmdbId] = !open; series.Touch(); });
            b.CornerRadius = new CornerRadius(4);
            titleView = b;
        }
        var head = K.Columns("Auto,Auto,Auto,*,Auto",
            titleView,
            snap.Packs.Count > 0 ? K.Text(snap.Packs.Count.ToString(), 17, FontWeights.SemiBold, Theme.Secondary).Pad(16, 4, 0, 0) : null,
            series.LoadingReleases.Contains(snap.Season) ? K.Spinner(16).Pad(16, 0, 0, 0) : null, null,
            K.Link("Chercher d'autres versions…", () => { tracker.SearchContext = m; Nav.Shared.Open("tracker"); }));
        var v = K.V(14, head);
        if (streamable && series.ReleaseErrors.GetValueOrDefault(snap.Season) is { } err)
            v.Children.Add(K.H(8, K.Text($"Recherche des versions : {err}", 12, null, Theme.Secondary, lines: 2),
                               K.Link("Réessayer", () => series.Show(snap.Season), 12)));
        if (open)
        {
            if (series.Releases.ContainsKey(snap.Season) && snap.Packs.Count == 0)
                v.Children.Add(K.Text("Pas de saison complète à télécharger.", 13, null, Theme.Secondary));
            else if (snap.Busy && snap.Packs.Count > 0)
                v.Children.Add(K.Text("Cette saison télécharge déjà : la reprendre en entier ferait des doublons.", 13, null, Theme.Secondary));
            if (snap.Packs.Count > 0)
                v.Children.Add(FicheUi.ReleaseList(snap.Packs, m, 4, _ => snap.Busy ? "Cette saison est déjà en téléchargement." : null));
        }
        v.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 0);
        return v;
    }

    /// Vignette d'un fichier de série sans numéro d'épisode (« Autres fichiers ») : photo 16:9, titre, progression.
    static FrameworkElement EpisodeCard(LibraryItem item, MediaFile file)
    {
        var pic = new Microsoft.UI.Xaml.Controls.Grid { Background = new SolidColorBrush(KCards.Gray(0.15)) };
        if (file.StillPath != null) pic.Children.Add(Images.View(TMDbClient.ImageUrl(file.StillPath, "w780"), decodeWidth: 600));
        else if (item.Media is { BackdropPath: not null } m) pic.Children.Add(Images.View(Images.Backdrop(m, "w780"), decodeWidth: 600).Also(i => i.Opacity = 0.5));
        var box = new AspectBox(9.0 / 16, pic) { CornerRadius = new CornerRadius(Theme.Corner) };
        if (file.InProgress && file.Duration > 0) box.Children.Add(KCards.Strip(file.Position / file.Duration, height: 3));
        if (file.Watched) box.Children.Add(KCards.WatchedCheck());
        var text = K.V(4,
            K.Caps($"ÉPISODE {file.Episode ?? 0}", 10, Theme.Secondary),
            K.Text(file.EpisodeTitle ?? file.FileName, 13, FontWeights.SemiBold, lines: 1),
            file.Duration > 0 ? K.Text(file.InProgress ? $"Reste {Format.Clock(file.Duration - file.Position)}" : Format.Clock(file.Duration), 11, FontWeights.Medium, Theme.Secondary) : null);
        var card = KCards.Card(K.V(10, box, text), () => Playback.Play(item, file, file.InProgress));
        card.Width = 300;
        Motion.HoverScale(card, box, 1.04f);
        card.Menu(() =>
        {
            var m = new MenuFlyout();
            m.Items.Add(KCards.Item("Lire depuis le début", () => Playback.Play(item, file, false)));
            m.Items.Add(KCards.Item(file.Watched ? "Marquer comme non vu" : "Marquer comme vu", () => LibraryStore.Shared.SetWatched([file.Path], !file.Watched)));
            m.Items.Add(KCards.Item("Afficher dans l'Explorateur", () => Shell.Reveal(file.Path)));
            return m;
        });
        return card;
    }

    // MARK: fiche d'un épisode

    /// La fiche d'un épisode. Une seule page : Télécharger → progression → Lire, d'elle-même. Précédent / suivant
    /// changent le contenu de la page, le retour ramène à la série, sur la même saison.
    public static FrameworkElement Episode(int tmdbId, int season, int episode)
    {
        var series = SeriesModel.Of(tmdbId);
        var current = new EpisodeKey(season, episode);
        var showAll = false;
        // passage à la saison voisine en attente de la liste de ses épisodes : +1 ou -1
        int? entering = null;
        ScrollViewer? page = null;
        Reactive? body = null;

        void Go(EpisodeKey to, int d)
        {
            entering = to.Season != current.Season && (!series.Episodes.TryGetValue(to.Season, out var l) || l.Count == 0) ? d : null;
            current = to;
            showAll = false;
            series.Selected = current.Season;
            series.Show(current.Season, current.Episode);
            body!.Rebuild();
            page?.ChangeView(null, 0, null, true);   // épisode suivant : la page repart du haut
        }

        body = new Reactive(() =>
        {
            if (entering is { } dd && series.Episodes.TryGetValue(current.Season, out var list) && list.Count > 0)
            {
                // la saison voisine est arrivée : son premier (ou dernier) épisode
                entering = null;
                var keys = list.Keys.Order().ToList();
                current = new EpisodeKey(current.Season, dd > 0 ? keys[0] : keys[^1]);
            }
            var snap = series.Snap(current.Season);
            var status = snap.Statuses.GetValueOrDefault(current.Episode) ?? new EpisodeStatus.Unknown();
            var v = K.V(40, EpisodeHero(series, current, snap, status), EpisodeDownloads(series, current));
            if (TrackerModel.Shared.Configured) v.Children.Add(EpisodeVersions(series, current, snap, status, showAll, () => { showAll = !showAll; body!.Rebuild(); }));
            v.Children.Add(Neighbours(series, current, snap, Go));
            v.Padding = new Thickness(0, 0, 0, 60);
            return v;
        }, SeriesSources(series));
        page = Scroll(body);
        page.Background = Theme.Brush(Theme.Background);
        page.Loaded += (_, _) =>
        {
            series.Selected = current.Season;
            series.Show(current.Season, current.Episode);
        };
        return page;
    }

    static FrameworkElement EpisodeHero(SeriesModel series, EpisodeKey cur, SeriesModel.Snapshot snap, EpisodeStatus status)
    {
        var info = series.Info(cur.Season, cur.Episode);
        var file = snap.Files.GetValueOrDefault(cur.Episode);
        var image = info?.StillPath ?? file?.StillPath ?? series.Media?.BackdropPath;
        var overview = info?.Overview ?? file?.EpisodeOverview ?? "";
        var back = KCards.Card(K.H(6, Icons.Make(Icons.ChevronLeft, 11, Theme.White(0.8)),
            K.Text($"{series.Media?.Title ?? "Série"} · {(cur.Season == 0 ? "Épisodes spéciaux" : $"Saison {cur.Season}")} · Épisode {cur.Episode}", 14, FontWeights.SemiBold, Theme.White(0.8))),
            () => Nav.Shared.Back()).Tip("Revenir à la série");
        back.HorizontalAlignment = HorizontalAlignment.Left;
        var title = K.Text(EpisodeText.Title(info, file, cur.Episode), 46, FontWeights.Black, lines: 2);
        title.MaxWidth = 760;
        title.HorizontalAlignment = HorizontalAlignment.Left;
        var metaText = string.Join(" · ", new[] { EpisodeText.Meta(info), info?.Rating is { } r ? "★ " + r.ToString("0.0", Format.Fr) : "" }.Where(s => s.Length > 0));
        var meta = K.H(8, K.Text(metaText, 14, FontWeights.Medium, Theme.White(0.8)),
            status is EpisodeStatus.Owned && file?.Quality?.StartsWith("4K", StringComparison.Ordinal) == true ? KCards.SpecBadge("4K") : null);
        TextBlock? over = null;
        if (overview.Length > 0)
        {
            over = K.Text(overview, 14, null, Theme.White(0.88), wrap: true);
            over.MaxWidth = 620;
            over.LineHeight = 20;
            over.HorizontalAlignment = HorizontalAlignment.Left;
            over.IsTextSelectionEnabled = true;
        }
        var v = K.V(14, back, title, meta, over, Credits(info), K.H(12, [.. EpisodeActions(series, cur, snap, status, file)]).Pad(0, 8, 0, 0),
            FicheUi.Warning(TrackerModel.Shared.GrabErrors.GetValueOrDefault(series.Key) is { } e ? $"Téléchargement impossible : {e}" : null));
        var hero = FicheUi.Hero(TMDbClient.ImageUrl(image, "w1280"), v);
        hero.Height = double.NaN;
        hero.MinHeight = FicheUi.HeroHeight;
        v.Margin = new Thickness(Theme.Margin, 190, Theme.Margin, 40);
        return hero;
    }

    static FrameworkElement? Credits(EpisodeInfo? info)
    {
        var directors = info?.Directors ?? [];
        var writers = info?.Writers ?? [];
        if (directors.Count == 0 && writers.Count == 0) return null;
        var g = new Microsoft.UI.Xaml.Controls.Grid { ColumnSpacing = 14, RowSpacing = 5 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(string label, List<string> names)
        {
            if (names.Count == 0) return;
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var r = g.RowDefinitions.Count - 1;
            var l = K.Text(label, 13, null, Theme.White(0.55));
            var t = K.Text(string.Join(", ", names), 13, null, Theme.White(0.88), wrap: true);
            Microsoft.UI.Xaml.Controls.Grid.SetRow(l, r); Microsoft.UI.Xaml.Controls.Grid.SetRow(t, r); Microsoft.UI.Xaml.Controls.Grid.SetColumn(t, 1);
            g.Children.Add(l); g.Children.Add(t);
        }
        Row("Réalisation", directors);
        Row("Scénario", writers);
        return g;
    }

    static IEnumerable<UIElement> EpisodeActions(SeriesModel series, EpisodeKey cur, SeriesModel.Snapshot snap, EpisodeStatus status, MediaFile? file)
    {
        var store = LibraryStore.Shared;
        var downloads = DownloadsModel.Shared;
        UIElement Note(string s) => new Border
        {
            Child = K.Text(s, 14, FontWeights.Medium, Theme.White(0.75)), Padding = new Thickness(18, 11, 18, 11),
            CornerRadius = new CornerRadius(100), Background = Theme.White(0.1),
        };
        switch (status)
        {
            case EpisodeStatus.Owned:
                if (file != null && store.Item(series.Key) is { } item)
                {
                    yield return KCards.PlayPill(file.InProgress ? "Reprendre" : "Lire", () => Playback.Play(item, file, file.InProgress));
                    if (file.InProgress) yield return KCards.CircleButton(Icons.Undo, () => Playback.Play(item, file, false), "Lire depuis le début");
                    yield return KCards.CircleButton(file.Watched ? Icons.Check : Icons.Eye, () => store.SetWatched([file.Path], !file.Watched),
                        file.Watched ? "Marquer comme non vu" : "Marquer comme vu");
                    yield return KCards.CircleButton(Icons.Folder, () => Shell.Reveal(file.Path), "Afficher dans l'Explorateur");
                }
                break;
            case EpisodeStatus.Sending: yield return FicheUi.DownloadPill(null, "Envoi au téléchargement…"); break;
            case EpisodeStatus.Arriving: yield return FicheUi.DownloadPill(null, "Ajout à la bibliothèque…"); break;
            case EpisodeStatus.Downloading(var hash, var p, var phase, var inPack):
            {
                var pct = $"{(int)(p * 100)} %";
                var label = phase == DownloadPhase.Downloading && downloads.Torrents.FirstOrDefault(t => t.Hash == hash) is { Dlspeed: > 0 } t
                    ? string.Join(" · ", new[] { pct, $"{Format.Size(t.Dlspeed)}/s", Format.Eta(t.Eta) }.Where(s => s.Length > 0))
                    : phase == DownloadPhase.Downloading ? pct : $"{phase.Label()} · {pct}";
                yield return FicheUi.DownloadPill(p, label + (inPack ? " · avec la saison" : ""));
                var stopped = phase is DownloadPhase.Paused or DownloadPhase.Error;
                yield return KCards.CircleButton(stopped ? Icons.Play : Icons.Pause, () =>
                {
                    if (stopped) downloads.Resume([hash]); else downloads.Pause([hash]);
                }, stopped ? "Reprendre" : "Mettre en pause");
                break;
            }
            case EpisodeStatus.Available:
                if (series.Recommended(cur.Episode, snap) is { } best)
                    yield return KCards.PlayPill("Télécharger", () => series.DownloadEpisode(cur.Season, cur.Episode), Icons.Download).Tip(best.Item.ReleaseName);
                else yield return Note("Aucune version ne correspond à tes préférences : choisis-en une plus bas.");
                break;
            case EpisodeStatus.InSeasonPack:
                if (snap.Plan.OfferPack)
                    yield return KCards.PlayPill($"Télécharger la saison {cur.Season}", () => series.DownloadSeason(cur.Season), Icons.Download)
                        .Tip("Cet épisode n'existe qu'en saison complète");
                else yield return Note("Seulement en saison complète");
                break;
            case EpisodeStatus.Upcoming:
                yield return Note(Format.Date(series.Info(cur.Season, cur.Episode)?.AirDate) is { } d ? $"Diffusion le {d}" : "Pas encore diffusé");
                break;
            case EpisodeStatus.Unavailable: yield return Note("Rien à télécharger pour l'instant"); break;
            default:
                if (!TrackerModel.Shared.Configured)
                    yield return KCards.SmallPill("Configurer les téléchargements", Icons.Settings, false, () => Nav.Shared.OpenRoot("settings:indexer"));
                else if (series.ReleaseErrors.ContainsKey(cur.Season)) yield return Note("L'indexeur n'a pas pu être consulté");
                else yield return K.Spinner(16).Align(HorizontalAlignment.Left, VerticalAlignment.Center);
                break;
        }
    }

    static FrameworkElement? EpisodeDownloads(SeriesModel series, EpisodeKey cur)
    {
        var hashes = DownloadsModel.Shared.AllTransfers(series.Key)
            .Where(t => !t.Torrent.IsDone && t.Covers(cur.Season, cur.Episode)).Select(t => t.Torrent.Hash).ToHashSet();
        return hashes.Count == 0 ? null : KCards.DownloadPanel(series.Key, showFinished: false, only: hashes);
    }

    static FrameworkElement EpisodeVersions(SeriesModel series, EpisodeKey cur, SeriesModel.Snapshot snap, EpisodeStatus status, bool showAll, Action toggle)
    {
        var tracker = TrackerModel.Shared;
        var list = series.Versions(cur.Season, cur.Episode);
        var head = K.Columns("Auto,Auto,Auto,*",
            K.Text(status is EpisodeStatus.Owned ? "Autres versions de cet épisode" : "Versions de cet épisode", 21, FontWeights.Bold),
            list.Count > 0 ? K.Text(list.Count.ToString(), 17, FontWeights.SemiBold, Theme.Secondary).Pad(16, 4, 0, 0) : null,
            series.LoadingReleases.Contains(cur.Season) || series.SearchingEpisodes.Contains(cur) ? K.Spinner(16).Pad(16, 0, 0, 0) : null, null);
        var v = K.V(14, head);
        if (series.ReleaseErrors.GetValueOrDefault(cur.Season) is { } e) v.Children.Add(FicheUi.Warning(e));
        else if (status.IsBusy)
            v.Children.Add(K.Text("Cet épisode est déjà en téléchargement : annule-le pour prendre une autre version.", 13, null, Theme.Secondary, wrap: true));
        else if (series.Releases.ContainsKey(cur.Season) && list.Count == 0)
            v.Children.Add(K.Text(snap.Packs.Count == 0 ? "Aucune version sur l'indexeur." : "Pas de version de cet épisode seul : il est dans la saison complète.",
                13, null, Theme.Secondary, wrap: true));
        var rows = K.V(2);
        var i = 0;
        foreach (var r in list.Take(showAll ? list.Count : 8))
        {
            rows.Children.Add(FicheUi.ReleaseRow(r, i == 0 && r.Score != null, tracker.IsSent(r), () => { if (series.Media is { } m) tracker.Grab(r, m); },
                SeriesModel.OverlapsBusy(r, snap) ? "Un épisode de cette version est déjà en téléchargement." : null,
                RankedRelease.IsFirstOther(list, i)));
            i++;
        }
        v.Children.Add(rows);
        if (list.Count > 8) v.Children.Add(K.Link(showAll ? "Moins de versions" : $"Afficher les {list.Count} versions", toggle, 13));
        v.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 0);
        return v;
    }

    /// L'épisode voisin. Saison voisine pas encore chargée : épisode 1 en attendant sa liste.
    static EpisodeKey? Neighbour(SeriesModel series, EpisodeKey cur, SeriesModel.Snapshot snap, int d)
    {
        int? next = d > 0 ? snap.Numbers.Where(n => n > cur.Episode).Cast<int?>().FirstOrDefault()
                          : snap.Numbers.Where(n => n < cur.Episode).Cast<int?>().LastOrDefault();
        if (next is { } n) return new EpisodeKey(cur.Season, n);
        var seasons = series.Seasons.Where(s => s > 0).ToList();
        if (snap.Numbers.Count == 0 || cur.Season <= 0) return null;
        int? s = d > 0 ? seasons.Where(x => x > cur.Season).Cast<int?>().FirstOrDefault() : seasons.Where(x => x < cur.Season).Cast<int?>().LastOrDefault();
        if (s is not { } season) return null;
        var list = series.Episodes.TryGetValue(season, out var l) ? l.Keys.Order().ToList() : [];
        return new EpisodeKey(season, list.Count == 0 ? 1 : d > 0 ? list[0] : list[^1]);
    }

    static FrameworkElement Neighbours(SeriesModel series, EpisodeKey cur, SeriesModel.Snapshot snap, Action<EpisodeKey, int> go)
    {
        FrameworkElement? Card(int d)
        {
            if (Neighbour(series, cur, snap, d) is not { } k) return null;
            var i = series.Info(k.Season, k.Episode);
            var other = k.Season != cur.Season;
            // saison précédente pas encore chargée : on ne connaît pas le numéro de son dernier épisode
            var detail = other && i == null ? $"Saison {k.Season}"
                : (other ? $"Saison {k.Season} · " : "") + $"{k.Episode}. " + EpisodeText.Title(i, null, k.Episode);
            var pic = new Border
            {
                Width = 128, Height = 72, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(KCards.Gray(0.16)),
                Child = Images.View(TMDbClient.ImageUrl(i?.StillPath ?? series.Media?.BackdropPath, "w780"), decodeWidth: 256),
            };
            var text = K.V(4, K.Caps(d < 0 ? "ÉPISODE PRÉCÉDENT" : "ÉPISODE SUIVANT", 10, Theme.Secondary), K.Text(detail, 13, FontWeights.SemiBold, lines: 1));
            text.MaxWidth = 240;
            text.VerticalAlignment = VerticalAlignment.Center;
            var h = K.H(14, d < 0 ? Icons.Make(Icons.ChevronLeft, 14).Align(HorizontalAlignment.Left, VerticalAlignment.Center) : null, pic, text,
                d > 0 ? Icons.Make(Icons.Chevron, 14).Align(HorizontalAlignment.Left, VerticalAlignment.Center) : null);
            var box = K.Box(h, Theme.White(0.05), 14, new Thickness(12));
            return KCards.Card(box, () => go(k, d));
        }
        return K.Columns("Auto,*,Auto", Card(-1), null, Card(1)).Pad(Theme.Margin, 0, Theme.Margin, 0);
    }
}
