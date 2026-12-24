using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Strapontin.App.Ui;

static partial class Pages
{
    /// Réglages : une page, les rubriques à gauche (comme les onglets de la fenêtre Réglages sur Mac).
    /// `section` : preferences, library, metadata, playback, downloads, indexer, iptv.
    public static FrameworkElement Settings(string? section) => new SettingsPage(section);
}

sealed class SettingsPage : Grid
{
    static readonly (string Id, string Title, string Glyph)[] Sections =
    [
        ("preferences", "Préférences", Icons.Person), ("library", "Bibliothèque", Icons.Folder), ("metadata", "Fiches", Icons.Info),
        ("playback", "Lecture", Icons.Play), ("downloads", "Téléchargements", Icons.Download), ("indexer", "Recherche", Icons.Antenna),
        ("iptv", "TV et streaming", Icons.Tv),
    ];

    readonly ContentControl content = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    readonly StackPanel menu = new() { Spacing = 2, Width = 220 };
    string current;

    public SettingsPage(string? section)
    {
        current = Sections.Any(s => s.Id == section) ? section! : Defaults.Get<string>("settingsTab") is { } t && Sections.Any(s => s.Id == t) ? t : "preferences";
        Background = Theme.Brush(Theme.Background);
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = K.V(18, K.Text("Réglages", 30, FontWeights.Bold), menu);
        left.Padding = new Thickness(Theme.Margin, 96, 20, 20);
        Children.Add(left);
        SetColumn(content, 1);
        Children.Add(content);
        Show(current);
    }

    void Show(string id)
    {
        current = id;
        Defaults.Set("settingsTab", id);
        menu.Children.Clear();
        foreach (var (sid, title, glyph) in Sections)
        {
            var on = sid == id;
            var b = K.Plain(K.Box(K.H(10, Icons.Make(glyph, 15, on ? Theme.White(1) : Theme.Secondary), K.Text(title, 14, on ? FontWeights.SemiBold : FontWeights.Normal)),
                on ? Theme.White(0.1) : null, 8, new Thickness(12, 9, 12, 9)), () => Show(sid));
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            menu.Children.Add(b);
        }
        var body = id switch
        {
            "library" => S.Library(),
            "metadata" => S.Metadata(),
            "playback" => S.Playback(),
            "downloads" => S.Downloads(),
            "indexer" => S.Indexer(),
            "iptv" => S.IPTV(),
            _ => S.Preferences(),
        };
        body.Padding = new Thickness(20, 96, Theme.Margin, 40);
        body.MaxWidth = 760;
        body.HorizontalAlignment = HorizontalAlignment.Left;
        content.Content = Pages.Scroll(body);
    }
}

/// Les rubriques des réglages, faites de sections (titre, lignes, explication), comme un formulaire groupé sur Mac.
static class S
{
    // MARK: briques

    public static FrameworkElement Section(string? header, string? footer, params UIElement?[] rows)
    {
        var box = new StackPanel { Spacing = 0 };
        var first = true;
        foreach (var r in rows)
        {
            if (r == null) continue;
            if (!first) box.Children.Add(new Border { Height = 1, Background = Theme.White(0.06), Margin = new Thickness(14, 0, 14, 0) });
            first = false;
            box.Children.Add(new Border { Padding = new Thickness(14, 10, 14, 10), Child = r });
        }
        return K.V(8, header == null ? null : K.Text(header, 13, FontWeights.SemiBold, Theme.Secondary).Pad(4, 0, 0, 0),
            K.Box(box, Theme.White(0.05), 10),
            footer == null ? null : K.Text(footer, 12, null, Theme.Secondary, wrap: true).Pad(4, 0, 4, 0));
    }

    public static FrameworkElement Row(string label, UIElement control)
    {
        var l = K.Text(label, 14, null, null, wrap: true);
        l.VerticalAlignment = VerticalAlignment.Center;
        var c = K.Columns("*,Auto", l, control);
        c.ColumnSpacing = 16;
        if (control is FrameworkElement f) f.VerticalAlignment = VerticalAlignment.Center;
        return c;
    }

    public static FrameworkElement Toggle(string label, Func<bool> get, Action<bool> set)
    {
        var t = new ToggleSwitch { IsOn = get(), OnContent = "", OffContent = "", MinWidth = 0 };
        t.Toggled += (_, _) => { if (t.IsOn != get()) set(t.IsOn); };
        return Row(label, t);
    }

    public static FrameworkElement Choice<T>(string label, IReadOnlyList<(T Value, string Title)> options, Func<T> get, Action<T> set)
    {
        var box = new ComboBox { MinWidth = 220 };
        foreach (var (_, title) in options) box.Items.Add(title);
        var now = get();
        box.SelectedIndex = Math.Max(0, options.ToList().FindIndex(o => EqualityComparer<T>.Default.Equals(o.Value, now)));
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) set(options[box.SelectedIndex].Value); };
        return Row(label, box);
    }

    public static FrameworkElement Field(string label, Func<string> get, Action<string> set, string? placeholder = null, bool secret = false, double width = 300)
    {
        if (secret)
        {
            var p = new PasswordBox { Password = get(), PlaceholderText = placeholder ?? "", Width = width };
            p.PasswordChanged += (_, _) => set(p.Password);
            return Row(label, p);
        }
        var t = new TextBox { Text = get(), PlaceholderText = placeholder ?? "", Width = width };
        t.TextChanged += (_, _) => set(t.Text);
        return Row(label, t);
    }

    public static FrameworkElement Number(string label, Func<int> get, Action<int> set, int min, int max, int step = 1)
    {
        var n = new NumberBox { Value = get(), Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5,
                                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 140 };
        n.ValueChanged += (_, _) => { if (!double.IsNaN(n.Value)) set((int)Math.Clamp(n.Value, min, max)); };
        return Row(label, n);
    }

    public static Button Action(string title, System.Action action, bool accent = false)
    {
        var b = new Button { Content = title };
        if (accent) b.Style = Shell.AccentStyle();
        b.Click += (_, _) => action();
        return b;
    }

    /// Un bouton « Tester » et son résultat à côté.
    public static FrameworkElement Test(string title, Func<Task<string>> run, params UIElement[] more)
    {
        var result = K.Text("", 12, null, Theme.Secondary, lines: 2);
        result.VerticalAlignment = VerticalAlignment.Center;
        Button? b = null;
        b = Action(title, async () =>
        {
            b!.IsEnabled = false;
            string text;
            try { text = await run(); } catch (Exception e) { text = e.Message; }
            await UiThread.Switch();
            result.Text = text;
            b.IsEnabled = true;
        });
        var h = K.H(10, b);
        foreach (var m in more) h.Children.Add(m);
        h.Children.Add(result);
        return h;
    }

    public static Expander Advanced(params UIElement?[] rows)
    {
        var v = new StackPanel { Spacing = 12 };
        foreach (var r in rows) if (r != null) v.Children.Add(r);
        return new Expander
        {
            Header = "Avancé", Content = v, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(0, 8, 0, 0),
        };
    }

    static StackPanel Page(params UIElement?[] sections)
    {
        var v = new StackPanel { Spacing = 26 };
        foreach (var s in sections) if (s != null) v.Children.Add(s);
        return v;
    }

    /// Une partie redessinée quand un modèle change (moteur choisi, playlists…).
    static FrameworkElement Live(Func<UIElement?> build, INotifyPropertyChanged source, params string[] props) => new Reactive(build, Reactive.On(source, props));

    // MARK: Préférences

    public static StackPanel Preferences()
    {
        var prefs = MyPrefs.Shared;
        MyPreferences M() => prefs.Mine;
        return Page(Section("Mes préférences",
            "Valent partout : le bouton Télécharger des fiches, les téléchargements automatiques de Ma liste, l'ordre des versions en streaming, l'audio et les sous-titres du lecteur. En VF, les sous-titres ne s'affichent que si l'audio n'est pas en français. Un titre téléchargé se lit depuis son fichier, sinon en streaming. Ce que tu choisis pour un film ou une série (menu ⋯ de sa fiche, ou dans le lecteur) passe avant.",
            Choice("Langue", Enum.GetValues<LanguagePref>().Select(l => (l, l.Label())).ToList(), () => M().Language, v => prefs.Mine = M() with { Language = v }),
            Choice("Qualité", QualityChoiceExt.All.Select(q => (q, q.Label())).ToList(), () => M().Quality, v => prefs.Mine = M() with { Quality = v }),
            Choice("Taille maximale d'un film", new[] { 0.0, 2, 4, 8, 15, 30 }.Select(g => (g, g == 0 ? "Sans limite" : $"{g:0} Go")).ToList(),
                () => M().MaxMovieGB, v => prefs.Mine = M() with { MaxMovieGB = v }),
            Choice("Taille maximale d'un épisode", new[] { 0.0, 1, 2, 4, 8 }.Select(g => (g, g == 0 ? "Sans limite" : $"{g:0} Go")).ToList(),
                () => M().MaxEpisodeGB, v => prefs.Mine = M() with { MaxEpisodeGB = v })));
    }

    // MARK: Bibliothèque

    public static StackPanel Library()
    {
        var settings = AppSettings.Shared;
        var store = LibraryStore.Shared;
        string? selected = null;
        Reactive? folders = null;
        folders = new Reactive(() =>
        {
            var list = new StackPanel { Spacing = 2 };
            foreach (var f in settings.Folders)
            {
                var path = f;
                var on = selected == path;
                var row = K.Plain(K.Box(K.H(10, Icons.Make(Icons.Folder, 14, Theme.Secondary), K.Text(path, 13, null, null, lines: 1)),
                    on ? new SolidColorBrush(Theme.Accent) { Opacity = 0.35 } : null, 6, new Thickness(8, 6, 8, 6)), () => { selected = path; folders!.Rebuild(); });
                row.HorizontalAlignment = HorizontalAlignment.Stretch;
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                list.Children.Add(row);
            }
            if (settings.Folders.Count == 0) list.Children.Add(K.Text("Aucun dossier.", 13, null, Theme.Secondary));
            var remove = Action("Retirer", () => { if (selected != null) { store.RemoveFolder(selected); selected = null; } });
            remove.IsEnabled = selected != null;
            return K.V(10, list, K.H(8, Action("Ajouter…", async () =>
            {
                if (await PickFolder() is { } p) store.AddFolder(p);
            }), remove));
        }, Reactive.On(settings, nameof(AppSettings.Folders)));

        return Page(
            Section("Dossiers surveillés", "Les nouveaux fichiers apparaissent tout seuls. Un rescan complet tourne aussi régulièrement.", folders,
                Advanced(Choice("Rescan complet", [(0, "Jamais"), (5, "Toutes les 5 min"), (15, "Toutes les 15 min"), (60, "Toutes les heures")],
                    () => settings.RescanMinutes, v => { settings.RescanMinutes = v; store.FoldersChanged(); }))),
            Updates());
    }

    /// Un dossier choisi dans l'Explorateur (sélecteur du système, rattaché à la fenêtre de l'app).
    public static async Task<string?> PickFolder()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary };
        picker.FileTypeFilter.Add("*");
        if (AppWindows.Main is { } w) WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(w));
        var folder = await picker.PickSingleFolderAsync();
        await UiThread.Switch();
        return folder?.Path;
    }

    static FrameworkElement Updates()
    {
        var u = AppUpdater.Shared;
        return Live(() => Section("Mises à jour",
            $"Version {u.CurrentVersion}. Chaque mise à jour est vérifiée (signature) avant d'être installée ; les téléchargements en cours continuent pendant la relance.",
            AppUpdater.Available
                ? Toggle("Rechercher automatiquement", () => u.AutomaticallyChecks, v => u.AutomaticallyChecks = v)
                : K.Text("Mises à jour intégrées désactivées dans cette copie (compilée sans adresse de mises à jour).", 13, null, Theme.Secondary, wrap: true),
            AppUpdater.Available
                ? K.H(10, Action("Rechercher maintenant", () => _ = u.CheckForUpdates(true)).Also(b => b.IsEnabled = !u.Checking),
                    u.Status is { } st ? K.Text(st, 12, null, Theme.Secondary, wrap: true).Also(t => t.VerticalAlignment = VerticalAlignment.Center) : null)
                : null),
            u, nameof(AppUpdater.Checking), nameof(AppUpdater.Status), nameof(AppUpdater.AutomaticallyChecks));
    }

    // MARK: Fiches

    public static StackPanel Metadata()
    {
        var settings = AppSettings.Shared;
        var store = LibraryStore.Shared;
        return Page(Section(null,
            "Les fiches viennent de TMDb, qui fournit aussi le lien IMDb. Une clé saisie ici remplace celle fournie avec l'app. IMDb n'a pas d'API publique : la note IMDb passe par OMDb (clé gratuite sur omdbapi.com).\n\nThis product uses TMDB and the TMDB APIs but is not endorsed, certified, or otherwise approved by TMDB.",
            Choice("Langue des fiches", [("fr-FR", "Français"), ("fr-CA", "Français (Canada)"), ("en-US", "Anglais")],
                () => settings.TMDbLanguage, v => settings.TMDbLanguage = v),
            Action("Ré-identifier les vidéos non reconnues", () => store.Rescan(retryNotFound: true)),
            // les clés sont fournies avec l'app : on n'y touche que pour mettre la sienne
            Advanced(
                Field("Clé TMDb", () => settings.TMDbKey, v => settings.TMDbKey = v,
                    Secrets.TMDbKey.Length == 0 ? "Obligatoire (gratuite sur themoviedb.org)" : "Clé fournie avec l'app", secret: true),
                Field("Clé OMDb (note IMDb, facultatif)", () => settings.OmdbKey, v => settings.OmdbKey = v, secret: true),
                Test("Tester la clé", async () =>
                {
                    await new TMDbClient(settings.EffectiveTMDbKey, settings.TMDbLanguage, settings.OmdbKey).Check();
                    return "✓ Clé valide";
                }))));
    }

    // MARK: Lecture

    public static StackPanel Playback()
    {
        var s = AppSettings.Shared;
        return Page(
            Section("Séries", "Les chapitres du fichier passent d'abord. Sinon Strapontin compare le son des épisodes d'une même saison, en arrière-plan, sur ce PC.",
                Toggle("Enchaîner l'épisode suivant", () => s.AutoplayNext, v => s.AutoplayNext = v),
                Toggle("Repérer les intros et génériques au son", () => s.DetectIntros, v => { s.DetectIntros = v; IntroAnalyzer.Shared.Schedule(); })),
            Section(null, "La langue de l'audio et des sous-titres se règle dans Préférences ; les codes (fre, eng…) en découlent et restent modifiables ici. Lecture directe par mpv, sans transcodage. Les réglages s'appliquent à la prochaine vidéo ouverte.",
                Advanced(
                    Field("Codes des langues audio", () => s.AudioLangs, v => s.AudioLangs = v),
                    Field("Codes des langues de sous-titres", () => s.SubLangs, v => s.SubLangs = v),
                    Choice("Décodage", [("auto-safe", "Matériel si fiable (recommandé)"), ("d3d11va", "Matériel (Direct3D 11)"), ("no", "Logiciel uniquement")],
                        () => s.Hwdec, v => s.Hwdec = v),
                    Toggle("Mise à l'échelle haute qualité", () => s.HighQuality, v => s.HighQuality = v),
                    Toggle("Audio en passthrough vers l'ampli (TrueHD, DTS-HD…)", () => s.Passthrough, v => s.Passthrough = v))),
            Section("Sous-titres en ligne", "Dans le lecteur, panneau Audio et sous-titres › « Chercher en ligne » : les sous-titres du film ou de l'épisode, quelle que soit la source. Clé gratuite : compte sur opensubtitles.com, puis « API consumers ». Sans compte, 5 téléchargements par jour ; avec un compte gratuit, 20. Les sous-titres déjà présents dans la vidéo passent avant, sans rien télécharger.",
                Field("Langues cherchées", () => s.OnlineSubLangs, v => s.OnlineSubLangs = v, "fr,en", width: 160),
                OpenSubtitlesAccountRow(),
                Advanced(Field("Ta clé API OpenSubtitles", () => s.OpenSubtitlesKey, v => s.OpenSubtitlesKey = v,
                    Secrets.OpenSubtitlesKey.Length == 0 ? "à créer sur opensubtitles.com" : "facultative : une clé est fournie avec l'app", secret: true))));
    }

    /// Compte OpenSubtitles facultatif : 20 téléchargements par jour au lieu de 5. Le mot de passe est gardé dans un
    /// fichier du dossier de l'app, jamais affiché.
    static FrameworkElement OpenSubtitlesAccountRow()
    {
        var account = OpenSubtitlesAccount.Shared;
        var user = new TextBox { Header = "Compte OpenSubtitles (facultatif)", PlaceholderText = "identifiant", Text = account.Username, Width = 300,
                                 HorizontalAlignment = HorizontalAlignment.Left };
        var password = new PasswordBox { Header = "Mot de passe", Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
        var busy = false;
        var connect = new Button();
        var forget = new Button { Content = "Oublier le compte" };
        var spinner = K.Spinner(16);
        var status = K.Text("", 12, null, Theme.Secondary, wrap: true);
        var left = K.Text("", 12, null, Theme.Secondary, wrap: true);
        void Refresh()
        {
            connect.Content = account.Connected ? "Se reconnecter" : "Se connecter";
            connect.IsEnabled = !busy && user.Text.Trim().Length > 0 && (password.Password.Length > 0 || account.HasCredentials);
            forget.Visibility = account.HasCredentials || account.Connected ? Visibility.Visible : Visibility.Collapsed;
            spinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            password.PlaceholderText = account.HasCredentials ? "enregistré" : "mot de passe du compte";
            status.Text = account.Status ?? "";
            status.Visibility = account.Status == null ? Visibility.Collapsed : Visibility.Visible;
            left.Text = account.RemainingText ?? "";
            left.Visibility = account.RemainingText == null ? Visibility.Collapsed : Visibility.Visible;
        }
        connect.Click += async (_, _) =>
        {
            busy = true; Refresh();
            await account.Save(user.Text, password.Password);
            password.Password = ""; busy = false; Refresh();
        };
        forget.Click += (_, _) => { account.Logout(); user.Text = ""; password.Password = ""; Refresh(); };
        user.TextChanged += (_, _) => Refresh();
        password.PasswordChanged += (_, _) => Refresh();
        var box = K.V(6, user, password, K.H(10, connect, forget, spinner), status, left);
        box.Watch(account, Refresh, nameof(OpenSubtitlesAccount.Connected), nameof(OpenSubtitlesAccount.Status),
                  nameof(OpenSubtitlesAccount.Remaining), nameof(OpenSubtitlesAccount.Username));
        Refresh();
        return box;
    }

    // MARK: Téléchargements

    public static StackPanel Downloads()
    {
        var engine = TorrentEngine.Shared;
        var s = AppSettings.Shared;
        var tracker = TrackerModel.Shared;
        // le client du moteur est gardé en cache : on le recrée avec les nouveaux réglages
        void Qbit(System.Action change) { change(); engine.Reset(); }
        return Page(Live(() => Page(
            Section(null, engine.Current == TorrentEngine.Backend.Builtin
                    ? "Rien à installer ni à régler : Strapontin télécharge lui-même (moteur Transmission, sans fenêtre). Les fichiers en cours restent à part et n'arrivent dans la bibliothèque qu'une fois complets. Partager après coup aide ton ratio sur les trackers privés."
                    : "Strapontin pilote ton qBittorrent par son interface Web.",
                Choice("Moteur", [(TorrentEngine.Backend.Builtin, "Intégré à Strapontin (recommandé)"), (TorrentEngine.Backend.Qbittorrent, "Mon qBittorrent")],
                    () => engine.Current, v => engine.Current = v),
                engine.Current == TorrentEngine.Backend.Builtin
                    ? Toggle("Continuer à partager quand Strapontin est fermé", () => engine.KeepSeeding, v => engine.KeepSeeding = v) : null,
                Test("Tester", async () =>
                {
                    engine.Reset();   // client recréé : prend en compte des réglages qBittorrent modifiés depuis
                    var client = await engine.Client();
                    var version = await client.Version();
                    return $"✓ Prêt (version {version})";
                })),
            Section("Versions", "Langue, qualité et tailles maximales : Réglages › Préférences. Chaque film ou série peut avoir les siens (menu ⋯ de sa fiche).",
                Toggle("Garder la qualité et la source des épisodes déjà téléchargés", () => tracker.Prefs.MatchExisting,
                    v => tracker.Prefs = tracker.Prefs with { MatchExisting = v })),
            engine.Current != TorrentEngine.Backend.Qbittorrent ? null : Section(null,
                "Dans qBittorrent : Outils › Options › Interface Web, coche « Interface utilisateur Web » et choisis un mot de passe.",
                Toggle("Brancher qBittorrent", () => s.QbitEnabled, v => Qbit(() => s.QbitEnabled = v)),
                Field("Adresse", () => s.QbitURL, v => Qbit(() => s.QbitURL = v)),
                Field("Utilisateur", () => s.QbitUser, v => Qbit(() => s.QbitUser = v)),
                Field("Mot de passe", () => s.QbitPassword, v => Qbit(() => s.QbitPassword = v), secret: true),
                Test("Tester", async () =>
                    {
                        var version = await new QbitClient(s.QbitURL, s.QbitUser, s.QbitPassword).Version();
                        return $"✓ qBittorrent {version}";
                    },
                    Action("Ajouter son dossier à la bibliothèque", async () =>
                    {
                        try
                        {
                            var p = await new QbitClient(s.QbitURL, s.QbitUser, s.QbitPassword).DefaultSavePath();
                            await UiThread.Switch();
                            LibraryStore.Shared.AddFolder(p);
                        }
                        catch (Exception) { }
                    })))), engine, nameof(TorrentEngine.Current)));
    }

    // MARK: Recherche (Indexeur Torznab)

    public static StackPanel Indexer()
    {
        var m = TrackerModel.Shared;
        return Page(
            Live(() =>
            {
                var add = Action("Ajouter un site public…", () => _ = SiteCatalogDialog.Show(), accent: true);
                var other = new DropDownButton { Content = "Autre source" };
                var menu = new MenuFlyout();
                var torznab = new MenuFlyoutItem { Text = "API Torznab (indexeur privé, Jackett, Prowlarr)" };
                torznab.Click += (_, _) => m.AddIndexer(IndexerKind.Torznab);
                var site = new MenuFlyoutItem { Text = "Site par sa définition Prowlarr" };
                site.Click += (_, _) => m.AddIndexer(IndexerKind.Site);
                menu.Items.Add(torznab);
                menu.Items.Add(site);
                other.Flyout = menu;
                return Section("Sources",
                    "Toutes les sources actives sont interrogées ensemble, et leurs résultats réunis. En cas de doublon, la plus haute dans la liste l'emporte ; si l'une est en panne, les autres répondent quand même. Les sites publics ne demandent ni compte ni clé. Les clés API d'un indexeur privé restent sur ce PC, dans des fichiers que toi seul peux lire.",
                    [.. m.Indexers.Select((ix, i) => IndexerSection(ix, i, m.Indexers.Count)),
                     m.Indexers.Count == 0 ? K.Text("Aucune source : ajoute un site public pour chercher et télécharger.", 13, null, Theme.Secondary) : null,
                     K.H(10, add, other)]);
            }, m, nameof(TrackerModel.Indexers)),
            Section("Suivi automatique", null,
                Toggle("Télécharger tout seul les films et séries suivis", () => m.AutoEnabled, v => m.AutoEnabled = v),
                Number("Vérifier toutes les (minutes)", () => m.CheckMinutes, v => m.CheckMinutes = v, 5, 240, 5)),
            Section("Versions préférées", null,
                Row("Langue et qualité", K.Link("Réglages › Préférences", () => Nav.Shared.Open("settings:preferences"), 13)),
                Number("Seeders minimum", () => m.Prefs.MinSeeders, v => m.Prefs = m.Prefs with { MinSeeders = v }, 0, 50)),
            K.Text("Ce que chaque source a répondu à chaque recherche est noté dans " + System.IO.Path.Combine(AppPaths.Logs, "recherches.log") + ".",
                   12, null, Theme.Secondary, wrap: true).Also(x => x.IsTextSelectionEnabled = true));
    }

    /// Résultat du dernier essai de chaque source (« … » pendant l'essai), gardé quand la liste est redessinée.
    static readonly Dictionary<string, string> SourceTests = [];
    static readonly HashSet<string> SourcesOpen = [];

    /// Une source : ligne repliée (interrupteur, nom, genre, état du dernier essai, menu), réglages dépliés en dessous.
    static FrameworkElement IndexerSection(IndexerConfig ix, int index, int count)
    {
        var m = TrackerModel.Shared;
        var def = TrackerModel.SiteDefinitionOf(ix);
        IndexerConfig Current() => m.Indexers.FirstOrDefault(x => x.Id == ix.Id) ?? ix;

        var testIcon = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        var testText = K.Text("", 12, null, FicheUi.Orange, wrap: true);
        // ce que la ligne dit de la source : essai en cours ou dernier essai, sinon pourquoi elle est ignorée
        string? Shown() => SourceTests.GetValueOrDefault(ix.Id) ?? m.LastTest(ix.Id)
            ?? (ix.Kind == IndexerKind.Site && ix.Enabled && def == null ? TrackerModel.NoDefinition : null);
        void ShowTest()
        {
            var test = Shown();
            testIcon.Content = test == null ? null
                : test == "…" ? K.Spinner(16)
                : Icons.Make(test.StartsWith('✓') ? Icons.Check : Icons.Warning, 14, test.StartsWith('✓') ? FicheUi.Green : FicheUi.Orange).Tip(test);
            testText.Text = test is { } x && x != "…" ? x : "";
            testText.Foreground = test is { } y && y.StartsWith('✓') ? Theme.Secondary : FicheUi.Orange;
            testText.Visibility = testText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        async void RunTest()
        {
            SourceTests[ix.Id] = "…";
            ShowTest();
            string r;
            try { r = await m.Test(Current()); } catch (Exception e) { r = e.Message; }
            await UiThread.Switch();
            SourceTests[ix.Id] = r;
            ShowTest();
        }

        var toggle = new ToggleSwitch { IsOn = ix.Enabled, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        toggle.Toggled += (_, _) => { if (toggle.IsOn != Current().Enabled) m.Update(ix.Id, x => x.Enabled = toggle.IsOn); };
        var host = (ix.Kind == IndexerKind.Site && ix.Endpoint.Length == 0 ? def?.Links.FirstOrDefault() : ix.Endpoint) is { } a
                   && Uri.TryCreate(a, UriKind.Absolute, out var u) ? u.Host : null;
        var subtitle = string.Join(" · ", new[] { ix.Kind == IndexerKind.Site ? "Site public" : "API Torznab", host }.OfType<string>());
        var name = K.H(6, K.Text(ix.Name.Length == 0 ? "Sans nom" : ix.Name, 14, FontWeights.Medium));
        if (index == 0 && count > 1) name.Children.Add(K.Text("prioritaire", 11, FontWeights.SemiBold, Theme.Secondary).Also(x => x.VerticalAlignment = VerticalAlignment.Center));
        var text = K.V(2, name, K.Text(subtitle, 12, null, Theme.Secondary, lines: 1), testText);
        text.Opacity = ix.Enabled ? 1 : 0.5;

        var menu = new MenuFlyout();
        void Item(string title, System.Action act, bool enabled = true)
        {
            var it = new MenuFlyoutItem { Text = title, IsEnabled = enabled };
            it.Click += (_, _) => act();
            menu.Items.Add(it);
        }
        Item("Tester", RunTest);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Monter", () => m.MoveIndexer(ix.Id, -1), index > 0);
        Item("Descendre", () => m.MoveIndexer(ix.Id, 1), index < count - 1);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Retirer cette source", () => { SourceTests.Remove(ix.Id); m.RemoveIndexer(ix.Id); });
        var more = new Button { Content = Icons.Make(Icons.More, 14), Flyout = menu, Background = Theme.White(0), BorderThickness = new Thickness(0),
                                VerticalAlignment = VerticalAlignment.Center }.Tip("Tester, déplacer, retirer");
        var row = K.Columns("Auto,*,Auto,Auto", toggle, text, testIcon.Pad(8, 0, 8, 0), more);
        row.ColumnSpacing = 6;

        var definitionName = ix.DefinitionId ?? "";
        UIElement?[] specific = ix.Kind == IndexerKind.Site
            ? [
                Field("Définition Prowlarr", () => definitionName, v => definitionName = v, "nom-du-site"),
                Test(def == null ? "Charger la définition" : "Mettre à jour la définition", async () =>
                {
                    var d = await m.LoadDefinition(ix.Id, definitionName);
                    if (d.UnsupportedReason is { } why) return $"Définition « {d.Name} » chargée, mais ce site {why} : Strapontin ne peut pas l'utiliser.";
                    // définition chargée : on vérifie tout de suite que le site se lit vraiment
                    var r = await m.Test(m.Indexers.FirstOrDefault(x => x.Id == ix.Id) ?? ix);
                    return $"Définition « {d.Name} » chargée. {r}";
                }),
                def == null ? null : K.Text($"{def.Name} : {(def.UnsupportedReason is { } why ? why + ", non géré" : "site public")}", 12, null, Theme.Secondary),
                Field("Adresse du site", () => ix.Endpoint, v => m.Update(ix.Id, x => x.Endpoint = v), def?.Links.FirstOrDefault() ?? "https://site.exemple/"),
                K.Text("Le nom du fichier de définition chez Prowlarr (sans .yml), ou l'adresse d'un fichier de définition. Adresse vide = celle de la définition ; ces sites changent souvent de domaine, mets ici le nouveau.", 12, null, Theme.Secondary, wrap: true),
            ]
            : [
                Field("Adresse de l'API Torznab", () => ix.Endpoint, v => m.Update(ix.Id, x => x.Endpoint = v, resetsBuild: true), "https://indexeur.exemple/api"),
                Field("Clé API", () => m.Key(ix.Id), v => m.SetKey(ix.Id, v), secret: true),
            ];
        var details = new StackPanel { Spacing = 12, Padding = new Thickness(0, 4, 0, 0) };
        UIElement?[] parts =
        [
            Field("Nom", () => ix.Name, v => m.Update(ix.Id, x => x.Name = v)),
            .. specific,
            Advanced(
                Field("Catégories films", () => ix.MovieCategories, v => m.Update(ix.Id, x => x.MovieCategories = v), "2000", width: 160),
                Field("Catégories séries", () => ix.TvCategories, v => m.Update(ix.Id, x => x.TvCategories = v), "5000", width: 160)),
            Test("Tester", () => m.Test(Current())),
            ix.FromBuild ? K.Text("Fournie par la configuration de build (.env). Modifie l'adresse ou la clé pour utiliser tes propres réglages.", 12, null, Theme.Secondary, wrap: true) : null,
        ];
        foreach (var e in parts) if (e != null) details.Children.Add(e);

        // une source pas encore réglée s'ouvre d'elle-même
        var unset = ix.Kind == IndexerKind.Site ? def == null : ix.Endpoint.Length == 0;
        var expander = new Expander
        {
            Header = row, Content = details, IsExpanded = unset || SourcesOpen.Contains(ix.Id),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(0, 8, 0, 0),
        };
        expander.Expanding += (_, _) => SourcesOpen.Add(ix.Id);
        expander.Collapsed += (_, _) => SourcesOpen.Remove(ix.Id);
        ShowTest();
        // l'état de chaque source se voit d'un coup d'œil à l'ouverture des réglages
        if (!SourceTests.ContainsKey(ix.Id) && ix.Enabled && m.IsReady(ix)) RunTest();
        return expander;
    }

    // MARK: TV et streaming

    public static StackPanel IPTV()
    {
        var store = IPTVStore.Shared;
        var diagnostics = new Dictionary<string, string>();
        string? testing = null;
        Reactive? list = null;
        list = new Reactive(() =>
        {
            var rows = new List<UIElement?>();
            foreach (var p in store.Playlists)
            {
                var playlist = p;
                var text = K.V(2, K.Text(p.Name, 13, FontWeights.SemiBold),
                    K.Text(p.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? "Adresse (gardée sur ce PC)" : Path.GetFileName(p.Source), 11, null, Theme.Secondary));
                var test = Action(testing == p.Id ? "Test…" : "Tester la connexion", async () =>
                {
                    testing = playlist.Id;
                    list!.Rebuild();
                    diagnostics[playlist.Id] = await IPTVStore.TestConnection(playlist);
                    await UiThread.Switch();
                    testing = null;
                    list.Rebuild();
                });
                test.IsEnabled = testing == null;
                var edit = Action("Modifier", () => _ = PlaylistEditor.Show(playlist));
                var delete = K.Plain(Icons.Make(Icons.Delete, 15, KCards.Red), () => store.Save(store.Playlists.Where(x => x.Id != playlist.Id).ToList())).Tip("Supprimer");
                var row = K.Columns("*,Auto,Auto,Auto", text, test.Pad(8, 0, 0, 0), edit.Pad(8, 0, 0, 0), delete.Pad(12, 0, 0, 0));
                rows.Add(diagnostics.GetValueOrDefault(p.Id) is { } d
                    ? K.V(6, row, K.Text(d, 11, null, Theme.Secondary, wrap: true).Also(t => { t.FontFamily = new("Cascadia Mono,Consolas"); t.IsTextSelectionEnabled = true; }))
                    : row);
            }
            var add = Action("Ajouter une playlist…", () => _ = PlaylistEditor.Show(new IPTVPlaylist { Name = "Ma playlist" }));
            var reload = store.Configured ? Action("Recharger maintenant", () => _ = store.Reload(true)).Also(b => b.IsEnabled = !store.Loading) : null;
            rows.Add(K.Columns("*,Auto", add, reload));
            if (store.Configured)
            {
                var refs = store.VodLookup.Refs;
                rows.Add(K.Text($"{store.Channels.Count:N0} chaînes · {refs.Count(r => r.Kind == IPTVKind.Movie):N0} films · {refs.Count(r => r.Kind == IPTVKind.Series && (r.Episode ?? 1) == 1):N0} séries"
                    + (store.VodLoading ? " · index en cours…" : ""), 13, null, Theme.Secondary));
            }
            if (store.Error is { } e) rows.Add(K.Label(e, Icons.Warning, 13, null, FicheUi.Orange));
            if (store.Configured)
                rows.Add(K.H(10, Action("Exporter les noms des chaînes…", () => { if (store.ExportNames() is { } path) Shell.Reveal(path); }),
                    K.Text("Noms, groupes et catégories seulement : aucune adresse ni identifiant.", 11, null, Theme.Secondary, wrap: true).Also(t => t.VerticalAlignment = VerticalAlignment.Center)));
            return Section("Playlists",
                "L'adresse d'une playlist (.m3u) ou un fichier, ou bien un compte : serveur, identifiant et mot de passe donnés par ton fournisseur. Les chaînes vont dans « En direct » ; les films et séries s'ajoutent comme source « Streaming » sur leur fiche. Adresses et identifiants restent sur ce PC, dans un fichier que toi seul peux lire.",
                [.. rows]);
        }, Reactive.On(store, nameof(IPTVStore.Playlists), nameof(IPTVStore.Channels), nameof(IPTVStore.VodLookup), nameof(IPTVStore.VodLoading),
            nameof(IPTVStore.Loading), nameof(IPTVStore.Error), nameof(IPTVStore.Configured)));
        return Page(list);
    }
}

/// Choisir un site public dans la liste de Prowlarr : recherche, puis « Ajouter », qui branche et essaie la source.
static class SiteCatalogDialog
{
    public static async Task Show()
    {
        if (AppWindows.Main?.Content?.XamlRoot is not { } root) return;
        var m = TrackerModel.Shared;
        var results = new Dictionary<string, string>();
        var adding = new HashSet<string>();
        var query = new TextBox { PlaceholderText = "Rechercher (nom, langue, films, séries, animés…)" };
        var showAll = new CheckBox { Content = "Sites à compte", MinWidth = 0 };
        var showUnsupported = new CheckBox { MinWidth = 0, FontSize = 12 };
        Reactive? body = null;
        UIElement Row(SiteCatalog.Entry e)
        {
            var title = K.H(6, K.Text(e.Name, 14, FontWeights.SemiBold),
                K.Box(K.Text(Language(e.Language), 11, FontWeights.SemiBold, Theme.Secondary), Theme.White(0.08), 4, new Thickness(5, 1, 5, 1))
                    .Also(x => x.VerticalAlignment = VerticalAlignment.Center));
            if (!e.IsPublic) title.Children.Add(K.Text("compte requis", 11, null, FicheUi.Orange).Also(x => x.VerticalAlignment = VerticalAlignment.Center));
            var text = K.V(3, title);
            if (e.Description.Length > 0) text.Children.Add(K.Text(e.Description, 12, null, Theme.Secondary, lines: 2));
            if (results.GetValueOrDefault(e.Id) is { } r) text.Children.Add(K.Text(r, 12, null, r.StartsWith('✓') ? FicheUi.Green : FicheUi.Orange, wrap: true));
            else if (m.UnsupportedReason(e.Id) is { } why) text.Children.Add(K.Text("Ne marche pas : " + why, 12, null, Theme.Secondary, wrap: true));
            else if (e.IsPublic && !m.IsVerified(e.Id)) text.Children.Add(K.Text("Vérification en cours…", 12, null, Theme.White(0.35)));
            UIElement right;
            if (adding.Contains(e.Id)) right = K.Spinner(18);
            else if (m.HasSite(e.Id)) right = K.Label("Ajouté", Icons.Check, 12, null, Theme.Secondary);
            else
            {
                var b = S.Action("Ajouter", async () =>
                {
                    adding.Add(e.Id);
                    body!.Rebuild();
                    var r = await m.AddSite(e);
                    await UiThread.Switch();
                    results[e.Id] = r;
                    adding.Remove(e.Id);
                    body.Rebuild();
                });
                b.IsEnabled = e.IsPublic && m.IsVerified(e.Id);
                right = b.Tip(!e.IsPublic ? "Ce site demande un compte : pas encore géré"
                    : m.UnsupportedReason(e.Id) != null ? "Strapontin ne sait pas lire ce site"
                    : !m.IsVerified(e.Id) ? "Vérification en cours : une vraie recherche est faite avant de le proposer"
                    : "Ajouter ce site : une vraie recherche est faite avant, il n'est gardé que s'il peut marcher");
            }
            ((FrameworkElement)right).VerticalAlignment = VerticalAlignment.Center;
            var c = K.Columns("*,Auto", text, right);
            c.ColumnSpacing = 12;
            c.Padding = new Thickness(0, 6, 0, 6);
            return c;
        }
        UIElement Build()
        {
            if (m.Catalog.Count == 0)
            {
                if (m.CatalogError is { } err)
                    return K.V(12, K.Label(err, Icons.Warning, 13, null, FicheUi.Orange), S.Action("Réessayer", () => _ = m.LoadCatalog(true)))
                        .Also(x => { x.HorizontalAlignment = HorizontalAlignment.Center; x.VerticalAlignment = VerticalAlignment.Center; });
                return K.V(10, new ProgressBar { Value = (m.CatalogProgress ?? 0) * 100, Width = 240 },
                           K.Text("Chargement de la liste des sites…", 13, null, Theme.Secondary),
                           K.Text("Une fois par semaine, quelques secondes.", 11, null, Theme.Secondary))
                    .Also(x => { x.HorizontalAlignment = HorizontalAlignment.Center; x.VerticalAlignment = VerticalAlignment.Center; });
            }
            // seuls les sites vérifiés (une vraie recherche a marché) sont proposés ; ceux en cours de vérification
            // apparaissent sans pouvoir être ajoutés ; ceux qui ne marchent pas, seulement sur demande
            var hidden = m.Catalog.Count(e => m.UnsupportedReason(e.Id) != null);
            showUnsupported.Content = $"Montrer aussi les sites qui ne marchent pas ({hidden})";
            var list = SiteCatalog.Filter(m.Catalog.Where(e => (showAll.IsChecked == true || e.IsPublic)
                                                               && (showUnsupported.IsChecked == true || m.UnsupportedReason(e.Id) == null)), query.Text)
                .OrderBy(e => m.IsVerified(e.Id) ? 0 : 1).ToList();
            if (list.Count == 0)
                return K.Text("Aucun site ne correspond.", 13, null, Theme.Secondary).Also(x => { x.HorizontalAlignment = HorizontalAlignment.Center; x.VerticalAlignment = VerticalAlignment.Center; });
            // les 300 premiers : la recherche affine
            var v = new StackPanel { Spacing = 0 };
            foreach (var e in list.Take(300)) v.Children.Add(Row(e));
            var scroll = new ScrollViewer { Content = v, Padding = new Thickness(0, 0, 14, 0) };
            if (m.Screening is not { } sc) return scroll;
            var g = new Grid { RowSpacing = 6 };
            g.RowDefinitions.Add(new RowDefinition());
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var status = K.H(8, K.Spinner(14), K.Text($"Vérification des sites : {sc.Done} / {sc.Total}", 12, null, Theme.Secondary));
            Grid.SetRow(status, 1);
            g.Children.Add(scroll);
            g.Children.Add(status);
            return g;
        }
        body = new Reactive(Build, Reactive.On(m, nameof(TrackerModel.Catalog), nameof(TrackerModel.CatalogProgress), nameof(TrackerModel.CatalogError),
                                               nameof(TrackerModel.Indexers), nameof(TrackerModel.Screening)));
        query.TextChanged += (_, _) => body.Rebuild();
        showAll.Checked += (_, _) => body.Rebuild();
        showAll.Unchecked += (_, _) => body.Rebuild();
        showUnsupported.Checked += (_, _) => body.Rebuild();
        showUnsupported.Unchecked += (_, _) => body.Rebuild();
        var top = K.V(10,
            K.Text("Des sites sans compte ni clé, décrits par Prowlarr et lus directement par Strapontin. Ajoute-en plusieurs : ils sont interrogés ensemble.", 13, null, Theme.Secondary, wrap: true),
            K.Columns("*,Auto", query, showAll.Pad(10, 0, 0, 0)), showUnsupported);
        var grid = new Grid { Width = 520, Height = 520, RowSpacing = 12 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(body, 1);
        grid.Children.Add(top);
        grid.Children.Add(body);
        var d = new ContentDialog
        {
            XamlRoot = root, Title = "Ajouter un site public", RequestedTheme = ElementTheme.Dark, Content = grid,
            CloseButtonText = "Terminé", DefaultButton = ContentDialogButton.Close,
        };
        _ = m.LoadCatalog();
        await Shell.Show(d);
    }

    /// « fr-FR » → « Français ».
    static string Language(string code)
    {
        var b = code.Split('-')[0];
        try
        {
            var n = new System.Globalization.CultureInfo(b).DisplayName;
            return n.Length > 0 && !n.StartsWith("Unknown", StringComparison.Ordinal) ? char.ToUpper(n[0]) + n[1..] : code;
        }
        catch (System.Globalization.CultureNotFoundException) { return code; }
    }
}

/// Ajouter ou modifier une playlist : adresse ou fichier, ou bien un compte (serveur, identifiant, mot de passe).
static class PlaylistEditor
{
    public static async Task Show(IPTVPlaylist playlist)
    {
        if (AppWindows.Main?.Content?.XamlRoot is not { } root) return;
        var store = IPTVStore.Shared;
        var name = new TextBox { Header = "Nom", Text = playlist.Name };
        var source = new TextBox { Text = playlist.Source, PlaceholderText = "https://… ou C:\\Users\\…\\liste.m3u" };
        var file = new Button { Content = "Fichier…" };
        file.Click += (_, _) =>
        {
            var owner = AppWindows.Main is { } w ? WinRT.Interop.WindowNative.GetWindowHandle(w) : IntPtr.Zero;
            if (Interop.FilePicker.Open(owner, "Playlists", ["m3u", "m3u8"]) is { } p) source.Text = p;
        };
        var server = new TextBox { Header = "Serveur", PlaceholderText = "http://serveur:port" };
        var user = new TextBox { Header = "Identifiant" };
        var password = new PasswordBox { Header = "Mot de passe" };
        // compte Xtream déjà enregistré : les trois champs plutôt que l'adresse complète
        var xtream = false;
        if (Uri.TryCreate(playlist.Source, UriKind.Absolute, out var u) && u.AbsolutePath.EndsWith("get.php", StringComparison.Ordinal))
        {
            var q = System.Web.HttpUtility.ParseQueryString(u.Query);
            if (q["username"] is { } un && q["password"] is { } pw)
            {
                xtream = true;
                var basePath = u.AbsolutePath[..^"/get.php".Length];
                server.Text = $"{u.Scheme}://{u.Authority}{basePath}";
                user.Text = un;
                password.Password = pw;
            }
        }
        var kinds = new SelectorBar();
        var byUrl = new SelectorBarItem { Text = "Adresse de la playlist ou fichier", IsSelected = !xtream };
        var byAccount = new SelectorBarItem { Text = "Compte (serveur et identifiants)", IsSelected = xtream };
        kinds.Items.Add(byUrl);
        kinds.Items.Add(byAccount);
        var urlPart = K.Columns("*,Auto", source, file.Pad(8, 0, 0, 0));
        var accountPart = K.V(10, server, user, password);
        void Mode()
        {
            var acc = kinds.SelectedItem == byAccount;
            urlPart.Visibility = acc ? Visibility.Collapsed : Visibility.Visible;
            accountPart.Visibility = acc ? Visibility.Visible : Visibility.Collapsed;
        }
        kinds.SelectionChanged += (_, _) => Mode();
        Mode();
        var guide = new TextBox { Header = "Guide des programmes", Text = playlist.Guide, PlaceholderText = "Sinon celui annoncé par la playlist" };
        var agent = new TextBox { Header = "Nom de lecteur envoyé", Text = playlist.UserAgent, PlaceholderText = $"Par défaut : {LiveOptions.DefaultUserAgent}" };
        var referer = new TextBox { Header = "Page d'origine", Text = playlist.Referer };
        var refresh = new NumberBox { Header = "Rafraîchir toutes les (heures)", Value = playlist.RefreshHours, Minimum = 1, Maximum = 72,
                                      SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 200, HorizontalAlignment = HorizontalAlignment.Left };
        var advanced = new Expander { Header = "Avancé", Content = K.V(10, guide, agent, referer), HorizontalAlignment = HorizontalAlignment.Stretch,
                                      HorizontalContentAlignment = HorizontalAlignment.Stretch };

        string? XtreamSource()
        {
            var s = server.Text.Trim();
            if (s.Length == 0 || user.Text.Length == 0 || password.Password.Length == 0) return null;
            if (!s.Contains("://")) s = "http://" + s;
            s = s.TrimEnd('/');
            return $"{s}/get.php?username={Uri.EscapeDataString(user.Text)}&password={Uri.EscapeDataString(password.Password)}&type=m3u_plus&output=ts";
        }

        var d = new ContentDialog
        {
            XamlRoot = root, Title = "Playlist", RequestedTheme = ElementTheme.Dark,
            Content = new ScrollViewer { Content = K.V(12, name, kinds, urlPart, accountPart, refresh, advanced).Size(520) },
            PrimaryButtonText = "Enregistrer", CloseButtonText = "Annuler", DefaultButton = ContentDialogButton.Primary,
        };
        void Valid() => d.IsPrimaryButtonEnabled = kinds.SelectedItem == byAccount ? XtreamSource() != null : source.Text.Trim().Length > 0;
        source.TextChanged += (_, _) => Valid();
        server.TextChanged += (_, _) => Valid();
        user.TextChanged += (_, _) => Valid();
        password.PasswordChanged += (_, _) => Valid();
        kinds.SelectionChanged += (_, _) => Valid();
        Valid();
        if (await Shell.Show(d) != ContentDialogResult.Primary) return;
        var updated = playlist with
        {
            Name = name.Text, Source = kinds.SelectedItem == byAccount ? XtreamSource() ?? playlist.Source : source.Text.Trim(),
            Guide = guide.Text.Trim(), UserAgent = agent.Text.Trim(), Referer = referer.Text.Trim(),
            RefreshHours = double.IsNaN(refresh.Value) ? playlist.RefreshHours : (int)refresh.Value,
        };
        var list = store.Playlists.ToList();
        var i = list.FindIndex(x => x.Id == updated.Id);
        if (i >= 0) list[i] = updated; else list.Add(updated);
        store.Save(list);
    }
}
