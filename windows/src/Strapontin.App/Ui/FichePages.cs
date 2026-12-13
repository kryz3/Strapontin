using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Strapontin.App.Ui;

/// Les fiches : film de la bibliothèque (DetailView), série (SeriesFicheView), aperçu d'un film qu'on n'a pas
/// (PreviewDetailView), personne (PersonView).
static partial class Pages
{
    /// La page d'une fiche, quelle que soit la porte d'entrée (affiche, recherche, téléchargement) : la fiche de la
    /// bibliothèque si on l'a (y compris après une correction : elle suit la redirection), sinon l'aperçu avec
    /// Télécharger. Quand un téléchargement arrive, ou qu'on supprime le film, la page bascule d'elle-même.
    public static FrameworkElement Fiche(MediaKind kind, int tmdbId)
    {
        var store = LibraryStore.Shared;
        var key = Media.MakeKey(kind, tmdbId);
        // on ne suit une redirection que si cette page montrait le titre : sinon, après une correction A → B,
        // ouvrir A depuis la recherche afficherait B
        var wasOwned = false;
        return new Switcher(() =>
        {
            var here = store.Item(key);
            if (here != null) wasOwned = true;
            var shown = here ?? (wasOwned ? store.Resolve(key) : null);
            if (shown != null && shown.Id != key) return "detail:" + shown.Id;
            // série : une seule page, possédée ou non (rien ne saute quand le premier épisode arrive)
            if (kind == MediaKind.Tv) return "series";
            return shown != null ? "detail:" + shown.Id : "preview";
        }, s => s switch
        {
            "series" => SeriesFiche(tmdbId),
            "preview" => Preview(kind, tmdbId),
            _ => MovieDetail(s[7..]),
        }, Reactive.On(store, nameof(LibraryStore.Items)));
    }

    /// Une entrée de la bibliothèque par son identifiant (« movie:603 », ou un groupe non identifié).
    public static FrameworkElement Detail(string itemId)
    {
        var store = LibraryStore.Shared;
        return new Switcher(() =>
        {
            // resolve : après « Corriger la fiche » ou une identification, la page suit la nouvelle fiche
            if (store.Resolve(itemId) is not { } item) return "gone";
            return item.Media is { Kind: MediaKind.Tv } m ? $"series:{m.TmdbId}" : "detail:" + item.Id;
        }, s =>
        {
            if (s == "gone")
            {
                // supprimé : on revient en arrière plutôt que de laisser une page morte
                UiThread.Post(() => Nav.Shared.Back());
                return null;
            }
            return s.StartsWith("series:", StringComparison.Ordinal) ? SeriesFiche(int.Parse(s[7..])) : MovieDetail(s[7..]);
        }, Reactive.On(store, nameof(LibraryStore.Items)));
    }

    // MARK: film de la bibliothèque

    /// Fiche immersive façon Apple TV : fond plein cadre, logo, Lire, versions, distribution.
    static FrameworkElement MovieDetail(string itemId)
    {
        var store = LibraryStore.Shared;
        if (store.Resolve(itemId) is not { } first) return new Microsoft.UI.Xaml.Controls.Grid();
        var m = first.Media;
        LibraryItem Item() => store.Resolve(itemId) ?? first;

        var head = new Reactive(() =>
        {
            var item = Item();
            return K.V(14,
                KCards.TitleLogo(item, 480, 160, 52),
                KCards.MetaLine(item),
                FicheUi.Tagline(m?.Tagline),
                FicheUi.Overview(m?.Overview),
                m == null ? K.Text("Fiche introuvable automatiquement. Choisis-la avec « Corriger la fiche ».", 13, null, FicheUi.Orange) : null,
                LibraryItemButtons(item).Pad(0, 8, 0, 0),
                m == null ? null : FicheUi.TitleChoiceSummary(m.Key, m.Kind));
        }, Reactive.On(store, nameof(LibraryStore.Items)));

        var v = K.V(44, FicheUi.Hero(m?.BackdropPath != null ? Images.Backdrop(m) : null, head),
            // nouvelle version… en cours de téléchargement pour cette fiche
            KCards.DownloadPanel(first.Id, showFinished: false),
            new Reactive(() => Versions(Item()), Reactive.On(store, nameof(LibraryStore.Items))),
            m?.Cast is { Count: > 0 } cast ? FicheUi.CastRow(cast) : null,
            m == null ? null : HomeRowsUi.SimilarShelf(m.Kind, m.TmdbId),
            About(first));
        v.Padding = new Thickness(0, 0, 0, 60);
        var page = Scroll(v);
        page.Background = Theme.Brush(Theme.Background);
        return page;
    }

    static FrameworkElement Versions(LibraryItem item)
    {
        var v = K.V(12, K.Text(item.Files.Count > 1 ? "Versions" : "Fichier", 21, FontWeights.Bold));
        foreach (var f in item.Files)
        {
            var detail = string.Join(" · ", new[] { f.Quality, Format.Size(f.Size), f.Duration > 0 ? Format.Clock(f.Duration) : null }.OfType<string>());
            var row = K.Columns("Auto,*",
                Icons.Make(Icons.Play, 18, Theme.White(0.9)).Align(HorizontalAlignment.Center, VerticalAlignment.Center).Size(30, 30),
                K.V(3, K.Text(f.FileName, 13, FontWeights.Medium, lines: 1), K.Text(detail, 11, null, Theme.Secondary)).Pad(14, 0, 0, 0));
            var box = K.Box(row, Theme.White(0.05), 10, new Thickness(12));
            var b = KCards.Card(box, () => Playback.Play(item, f, f.InProgress));
            b.MaxWidth = 720;
            b.HorizontalAlignment = HorizontalAlignment.Left;
            b.PointerEntered += (_, _) => box.Background = Theme.White(0.09);
            b.PointerExited += (_, _) => box.Background = Theme.White(0.05);
            v.Children.Add(b);
        }
        v.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 0);
        return v;
    }

    static FrameworkElement About(LibraryItem item)
    {
        var m = item.Media;
        var facts = new Microsoft.UI.Xaml.Controls.Grid { ColumnSpacing = 14, RowSpacing = 8 };
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Info(string label, string? value)
        {
            if (value is not { Length: > 0 }) return;
            facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var r = facts.RowDefinitions.Count - 1;
            var l = K.Text(label, 12, null, Theme.Secondary);
            var t = K.Text(value, 12, lines: 2);
            t.IsTextSelectionEnabled = true;
            Microsoft.UI.Xaml.Controls.Grid.SetRow(l, r); Microsoft.UI.Xaml.Controls.Grid.SetRow(t, r); Microsoft.UI.Xaml.Controls.Grid.SetColumn(t, 1);
            facts.Children.Add(l); facts.Children.Add(t);
        }
        Info("Titre original", m?.OriginalTitle);
        Info("Genres", m == null ? null : string.Join(", ", m.Genres));
        Info("Sortie", item.Year?.ToString());
        Info("Note TMDb", m?.Rating is { } rt ? rt.ToString("0.0", Format.Fr) + " / 10" : null);
        Info("Note IMDb", m?.ImdbRating);
        Info("Qualité", item.BestQuality);
        Info("Dossier", item.Files.FirstOrDefault() is { } f ? Path.GetDirectoryName(f.Path) : null);
        TextBlock? overview = null;
        if (m?.Overview is { Length: > 0 } o)
        {
            overview = K.Text(o, 13, null, Theme.White(0.8), wrap: true);
            overview.MaxWidth = 520;
            overview.LineHeight = 19;
            overview.IsTextSelectionEnabled = true;
        }
        var row = K.Columns("Auto,*", overview, facts.Pad(overview == null ? 0 : 40, 0, 0, 0));
        row.VerticalAlignment = VerticalAlignment.Top;
        return K.V(14, K.Text("À propos", 21, FontWeights.Bold), row).Pad(Theme.Margin, 0, Theme.Margin, 0);
    }

    /// Boutons de l'en-tête d'une entrée de la bibliothèque (film ou série) : Lecture, Ma liste, et le reste dans ….
    public static FrameworkElement LibraryItemButtons(LibraryItem item)
    {
        var store = LibraryStore.Shared;
        var tracker = TrackerModel.Shared;
        var h = K.H(12);
        static string Tag(MediaFile f) => f.Season is { } s && f.Episode is { } e ? $"S{s}, É{e}" : "";
        // la meilleure source d'un clic, les autres (fichier, streaming) dans le menu à côté
        if (item.Media is { } m && (item.ResumeTarget ?? item.NextUp ?? item.Files.FirstOrDefault()) is { } f && Watch.Key(f) is { } k)
            h.Children.Add(FicheUi.PlaySourceButton(k, m.Title, [m.Title, m.OriginalTitle ?? ""], m.Year));
        else if (item.ResumeTarget is { } r)
            h.Children.Add(KCards.PlayPill($"Reprendre {Tag(r)}", () => Playback.Play(item, null, true)).Tip($"Reprendre à {Format.Clock(r.Position)}"));
        else
            h.Children.Add(KCards.PlayPill(item.Kind == MediaKind.Tv ? $"Lire {(item.NextUp is { } n ? Tag(n) : "")}" : "Lire", () => Playback.Play(item, null, false)));
        if (item.Media is { } media) h.Children.Add(FicheUi.MyListButton(media));
        Button? more = null;
        more = FicheUi.More(() =>
        {
            var menu = new MenuFlyout();
            if (item.ResumeTarget != null) menu.Items.Add(KCards.Item("Lire depuis le début", () => Playback.Play(item, null, false)));
            if (item.Media is { } mm) menu.Items.Add(FicheUi.TitleChoiceMenu(mm.Key, mm.Kind));
            // une série se marque par épisode ou par saison (sur sa fiche), pas en bloc
            if (item.Kind != MediaKind.Tv)
                menu.Items.Add(KCards.Item(item.AllWatched ? "Marquer comme non vu" : "Marquer comme vu",
                    () => store.SetWatched(item.Files.Select(x => x.Path), !item.AllWatched)));
            if (item.Media is { } m2 && tracker.Configured)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(KCards.Item("Télécharger une autre version…", () => _ = FicheUi.VersionsDialog(more!.XamlRoot, m2)));
                if (m2.Kind == MediaKind.Tv)
                    menu.Items.Add(KCards.Item("Télécharger les saisons manquantes", () => { tracker.Unfollow(m2.Key); tracker.Follow(m2, backfill: true); }));
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(KCards.Item("Corriger la fiche…", () => _ = FicheUi.MatchDialog(more!.XamlRoot, item)));
            if (item.Media?.ImdbId is { } imdb) menu.Items.Add(KCards.Item("Voir sur IMDb", () => Shell.Open($"https://www.imdb.com/title/{imdb}/")));
            if (item.Files.FirstOrDefault() is { } ff) menu.Items.Add(KCards.Item("Afficher dans l'Explorateur", () => Shell.Reveal(ff.Path)));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(KCards.Item("Supprimer…", () => _ = Shell.ConfirmDelete(more!.XamlRoot, DeleteRequest.Item(item)), true));
            if (item.Kind == MediaKind.Tv && item.Files.Any(x => x.Watched))
                menu.Items.Add(KCards.Item("Supprimer les épisodes vus…", () => _ = Shell.ConfirmDelete(more!.XamlRoot, DeleteRequest.Watched(item)), true));
            return menu;
        });
        h.Children.Add(more);
        return h;
    }

    // MARK: aperçu d'un film qu'on n'a pas

    /// Fiche d'un film qu'on n'a pas : même mise en page, avec « Télécharger » (la meilleure version d'un clic),
    /// la progression, puis « Lire » quand c'est arrivé.
    static FrameworkElement Preview(MediaKind kind, int tmdbId)
    {
        var key = Media.MakeKey(kind, tmdbId);
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false };
        var page = Scroll(host);
        page.Background = Theme.Brush(Theme.Background);
        var c = ForYouModel.Shared.Client();
        if (c == null) { host.Content = FicheUi.MissingTMDbKey().Pad(0, 160, 0, 0); return page; }
        host.Content = FicheUi.Skeleton();

        List<RankedRelease> versions = [];
        var loadingVersions = false;
        string? versionsError = null;
        var versionsOpen = true;
        Media? media = null;
        Reactive? head = null, versionsBox = null;
        FrameworkElement? versionsAnchor = null;

        async Task LoadVersions(Media m)
        {
            if (!TrackerModel.Shared.Configured) return;
            loadingVersions = true; versionsError = null;
            head?.Rebuild(); versionsBox?.Rebuild();
            try { versions = await TrackerModel.Shared.Versions(m); }
            catch (Exception e) { versionsError = e.Message; versions = []; }
            await UiThread.Switch();
            loadingVersions = false;
            head?.Rebuild(); versionsBox?.Rebuild();
        }

        void ShowVersions()
        {
            versionsOpen = true;
            versionsBox?.Rebuild();
            versionsAnchor?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = true });
        }

        UIElement Buttons(Media m)
        {
            var store = LibraryStore.Shared;
            var tracker = TrackerModel.Shared;
            var downloads = DownloadsModel.Shared;
            var h = K.H(12);
            var hasStream = Sources.Now(new TitleKey(MediaKind.Movie, tmdbId), [m.Title, m.OriginalTitle ?? ""], m.Year).Count > 0;
            // trois façons de regarder, selon ce qui est disponible : la bibliothèque, le streaming IPTV, le téléchargement
            if (kind == MediaKind.Movie && store.Item(key) == null)
                h.Children.Add(FicheUi.PlaySourceButton(new TitleKey(MediaKind.Movie, tmdbId), m.Title, [m.Title, m.OriginalTitle ?? ""], m.Year));
            if (store.Item(key) is { } item)
                h.Children.Add(KCards.PlayPill("Lire", () => Playback.Play(item, null, false)));
            else if (ActiveTorrent(key, versions) is { } t)
            {
                h.Children.Add(FicheUi.DownloadPill(t.Progress, t.IsDone ? "Ajout à la bibliothèque…" : PillLabel(t)).Tip(t.Name));
                if (!t.IsDone)
                {
                    var paused = t.Phase() == DownloadPhase.Paused;
                    h.Children.Add(KCards.CircleButton(paused ? Icons.Play : Icons.Pause,
                        () => { if (paused) downloads.Resume([t.Hash]); else downloads.Pause([t.Hash]); }, paused ? "Reprendre" : "Mettre en pause"));
                }
            }
            else if (tracker.Pending.Contains(key)) h.Children.Add(FicheUi.DownloadPill(null, "Envoi au téléchargement…"));
            else if (!tracker.Configured && !hasStream)
                h.Children.Add(KCards.SmallPill("Configurer les téléchargements", Icons.Settings, false, () => Nav.Shared.OpenRoot("settings:indexer"))
                    .Tip("Réglages › Téléchargements : où chercher les versions à télécharger"));
            else if (versions.FirstOrDefault(r => r.Score != null) is { } best)
            {
                // déjà regardable en streaming : télécharger devient secondaire
                if (hasStream) h.Children.Add(KCards.CircleButton(Icons.Download, () => tracker.Grab(best, m), "Télécharger (la meilleure version selon tes réglages)"));
                else h.Children.Add(KCards.PlayPill("Télécharger", () => tracker.Grab(best, m), Icons.Download).Tip("La meilleure version selon tes réglages"));
            }
            else if (versions.Count > 0)
                // des versions existent mais aucune ne colle aux préférences : on mène à la liste plutôt que rien
                h.Children.Add(KCards.PlayPill("Choisir une version", ShowVersions, Icons.List)
                    .Tip("Aucune version ne correspond à tes préférences (langue, qualité, sources). Choisis-en une dans la liste."));
            else if (loadingVersions) h.Children.Add(K.Spinner(18).Align(HorizontalAlignment.Left, VerticalAlignment.Center));
            // façon Netflix : Lecture, Ma liste, et le reste dans …
            h.Children.Add(FicheUi.MyListButton(m));
            h.Children.Add(FicheUi.More(() =>
            {
                var menu = new MenuFlyout();
                menu.Items.Add(FicheUi.TitleChoiceMenu(key, kind));
                menu.Items.Add(new MenuFlyoutSeparator());
                if (tracker.Configured) menu.Items.Add(KCards.Item("Choisir une version à télécharger…", ShowVersions));
                else menu.Items.Add(KCards.Item("Configurer les téléchargements…", () => Nav.Shared.OpenRoot("settings:indexer")));
                if (m.ImdbId is { } imdb) menu.Items.Add(KCards.Item("Voir sur IMDb", () => Shell.Open($"https://www.imdb.com/title/{imdb}/")));
                return menu;
            }));
            return h;
        }

        UIElement? VersionsSection(Media m)
        {
            var tracker = TrackerModel.Shared;
            if (!tracker.Configured) return null;
            var title = KCards.Card(K.Label("Versions à télécharger", versionsOpen ? Icons.Down : Icons.Chevron, 21, FontWeights.Bold),
                () => { versionsOpen = !versionsOpen; versionsBox?.Rebuild(); });
            title.HorizontalAlignment = HorizontalAlignment.Left;
            var head2 = K.Columns("Auto,Auto,Auto,*,Auto", title,
                versions.Count > 0 ? K.Text(versions.Count.ToString(), 17, FontWeights.SemiBold, Theme.Secondary).Pad(16, 4, 0, 0) : null,
                loadingVersions ? K.Spinner(16).Pad(16, 0, 0, 0) : null, null,
                // dépannage seulement : la fiche cherche déjà toute seule
                K.Link("Chercher d'autres versions…", () => { tracker.SearchContext = m; Nav.Shared.Open("tracker"); }));
            var v = K.V(14, head2);
            if (versionsError != null) v.Children.Add(FicheUi.Warning(versionsError));
            else if (!loadingVersions && versions.Count == 0)
                v.Children.Add(K.Text("Rien à télécharger pour l'instant. Ajoute-le à Ma liste (+) pour le récupérer dès sa sortie.", 13, null, Theme.Secondary, wrap: true));
            if (versionsOpen && versions.Count > 0) v.Children.Add(FicheUi.ReleaseList(versions, m, 3));
            v.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 0);
            return v;
        }

        void Show(Media m)
        {
            head = new Reactive(() => K.V(14,
                    KCards.LogoOrTitle(m.LogoPath, m.Title, 480, 160, 52),
                    FicheUi.PreviewMeta(m),
                    FicheUi.Tagline(m.Tagline),
                    FicheUi.Overview(m.Overview),
                    K.V(10, Buttons(m), FicheUi.Warning(TrackerModel.Shared.GrabErrors.GetValueOrDefault(key) is { } e ? $"Téléchargement impossible : {e}" : null)).Pad(0, 8, 0, 0),
                    FicheUi.TitleChoiceSummary(key, kind),
                    FicheUi.Warning(TrackerModel.Shared.Error)),
                Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Sending), nameof(TrackerModel.GrabErrors), nameof(TrackerModel.Error)),
                Reactive.On(DownloadsModel.Shared, nameof(DownloadsModel.Torrents)), Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items)),
                Reactive.On(IPTVStore.Shared, nameof(IPTVStore.VodLookup)));
            versionsBox = new Reactive(() => VersionsSection(m), Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Sending)));
            versionsAnchor = versionsBox;
            var v = K.V(44, FicheUi.Hero(TMDbClient.ImageUrl(m.BackdropPath, "w1280"), head),
                KCards.DownloadPanel(key), versionsBox,
                m.Cast is { Count: > 0 } cast ? FicheUi.CastRow(cast) : null,
                HomeRowsUi.SimilarShelf(kind, tmdbId));
            v.Padding = new Thickness(0, 0, 0, 60);
            host.Content = v;
            // langue, qualité ou tailles changées (pour ce titre ou dans Mes préférences) : la meilleure version change
            var last = PrefsKey();
            v.Watch(MyPrefs.Shared, () =>
            {
                var now = PrefsKey();
                if (now == last) return;
                last = now;
                _ = LoadVersions(m);
            }, false);
        }

        string PrefsKey() => $"{MyPrefs.Shared.Choice(key)}|{MyPrefs.Shared.Mine}";

        _ = Load();
        async Task Load()
        {
            var t0 = Perf.Now;
            try
            {
                media = await c.Details(kind, tmdbId);
                await UiThread.Switch();
                Perf.Log($"fiche {kind.Raw()}:{tmdbId}", t0);
                Show(media);
                await LoadVersions(media);
            }
            catch (Exception e)
            {
                await UiThread.Switch();
                host.Content = FicheUi.Failed(e.Message);
            }
        }
        return page;
    }

    /// « 42 % · 3,2 Mo/s · 5 min » pendant le téléchargement, sinon l'état (« En pause », « En attente de sources »…).
    static string PillLabel(Torrent t)
    {
        var pct = $"{(int)(t.Progress * 100)} %";
        if (t.Dlspeed <= 0) return $"{pct} · {t.StateLabel}";
        return string.Join(" · ", new[] { pct, $"{Format.Size(t.Dlspeed)}/s", Format.Eta(t.Eta) }.Where(s => s.Length > 0));
    }

    /// Torrent de cette fiche chez le moteur : rattaché à la fiche (envoyé d'ici, glissé-déposé et reconnu…),
    /// ou une des versions listées. Les torrents en cours passent avant ceux qui sont finis.
    static Torrent? ActiveTorrent(string key, IReadOnlyList<RankedRelease> versions)
    {
        var d = DownloadsModel.Shared;
        var linked = d.TorrentsFor(key);
        if ((linked.FirstOrDefault(t => !t.IsDone) ?? linked.FirstOrDefault()) is { } t1) return t1;
        foreach (var h in TrackerModel.Shared.Hashes(key))
            if (d.Torrents.FirstOrDefault(t => t.Hash.Equals(h, StringComparison.OrdinalIgnoreCase)) is { } t2) return t2;
        var hashes = versions.Select(v => v.Item.InfoHash?.ToLowerInvariant()).OfType<string>().ToHashSet();
        return d.Torrents.FirstOrDefault(t => hashes.Contains(t.Hash.ToLowerInvariant()));
    }

    // MARK: personne

    /// Page d'une personne : photo, biographie, filmographie (films et séries, ceux de la bibliothèque cochés).
    public static FrameworkElement Person(int personId)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        host.Content = K.V(34,
            K.Columns("Auto,*", KCards.Skeleton(220, 220, 110),
                K.V(12, KCards.Skeleton(300, 34, 6), KCards.Skeleton(220, 12, 4), KCards.Skeleton(560, 70, 4)).Pad(30, 0, 0, 0)).Pad(Theme.Margin, 0, Theme.Margin, 0),
            KCards.SkeletonShelf("Filmographie"));
        var page = Scroll(K.V(0, host).Pad(0, 96, 0, 40));
        _ = Load();
        async Task Load()
        {
            if (ForYouModel.Shared.Client() is not { } c) { host.Content = FicheUi.Failed("Ajoute une clé TMDb dans les réglages."); return; }
            try
            {
                var d = await c.Person(personId);
                await UiThread.Switch();
                host.Content = K.V(34, PersonHeader(d), KCards.TMDbShelf("Filmographie", d.Credits, grid: true));
            }
            catch (Exception e) { await UiThread.Switch(); host.Content = FicheUi.Failed(e.Message); }
        }
        return page;
    }

    static FrameworkElement PersonHeader(TMDbPersonDetails d)
    {
        var facts = new[] { Department(d.Person.Department), Birth(d.Birthday, d.PlaceOfBirth) }.OfType<string>().ToList();
        var text = K.V(10, K.Text(d.Person.Name, 36, FontWeights.Bold),
            facts.Count > 0 ? K.Text(string.Join(" · ", facts), 13, null, Theme.Secondary) : null);
        if (d.Biography.Length > 0)
        {
            var bio = K.Text(d.Biography, 14, null, Theme.White(0.85), lines: 6);
            bio.MaxWidth = 640;
            bio.HorizontalAlignment = HorizontalAlignment.Left;
            var more = K.Link("Lire la suite", () => { }, 13);
            more.Click += (_, _) =>
            {
                var open = bio.MaxLines == 0;
                bio.MaxLines = open ? 6 : 0;
                more.Content = open ? "Lire la suite" : "Moins";
            };
            text.Children.Add(bio);
            text.Children.Add(more);
        }
        return K.Columns("Auto,*", FicheUi.PersonPhoto(d.Person.ProfilePath, d.Person.Name, 220), text.Pad(30, 0, 0, 0)).Pad(Theme.Margin, 0, Theme.Margin, 0);
    }

    static string? Department(string? d) => d switch
    {
        "Acting" => "Acteur, actrice",
        "Directing" => "Réalisation",
        "Writing" => "Scénario",
        "Production" => "Production",
        _ => d,
    };

    static string? Birth(string? date, string? place)
    {
        if (date is not { Length: >= 4 }) return place;
        var y = date[..4];
        return place != null ? $"Né(e) en {y} · {place}" : $"Né(e) en {y}";
    }
}
