using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;

namespace Strapontin.App.Ui;

/// Premier lancement : un assistant court qui explique chaque étape. Tout est facultatif sauf de savoir où sont tes
/// vidéos ; « Passer » ferme l'assistant à tout moment, et il se rouvre depuis le menu (roue dentée › Assistant).
static class Welcome
{
    public const string DoneKey = "welcomeDone";
    const int Steps = 5;

    public static bool Done => Defaults.Get<bool>(DoneKey);

    public static async Task Show(XamlRoot? root)
    {
        root ??= Shell.MainRoot;
        if (root == null) return;
        var step = 0;
        var body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Height = 330 };
        var dots = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 0, 0, 24) };
        for (var i = 0; i < Steps; i++) dots.ColumnDefinitions.Add(new ColumnDefinition());
        var d = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = ElementTheme.Dark, Content = K.V(0, dots, body).Size(500),
            PrimaryButtonText = "Continuer", SecondaryButtonText = "Passer", DefaultButton = ContentDialogButton.Primary,
        };
        void Draw()
        {
            dots.Children.Clear();
            for (var i = 0; i < Steps; i++)
            {
                var bar = new Rectangle { Height = 4, RadiusX = 2, RadiusY = 2, Fill = i <= step ? Theme.AccentBrush : Theme.White(0.15) };
                Grid.SetColumn(bar, i);
                dots.Children.Add(bar);
            }
            body.Content = Page(step);
            d.PrimaryButtonText = step == Steps - 1 ? "Commencer" : "Continuer";
            d.SecondaryButtonText = step == Steps - 1 ? "" : "Passer";
            d.CloseButtonText = step > 0 ? "Retour" : "";
        }
        // Continuer et Retour changent de page sans fermer la boîte
        d.PrimaryButtonClick += (_, e) => { if (step < Steps - 1) { e.Cancel = true; step++; Draw(); } };
        d.CloseButtonClick += (_, e) => { if (step > 0) { e.Cancel = true; step--; Draw(); } };
        Draw();
        await Shell.Show(d);
        Defaults.Set(DoneKey, true);
    }

    static FrameworkElement Page(int step) => step switch
    {
        0 => Make("Bienvenue dans Strapontin", Icons.Film,
            "Tes films et séries, ce que tu télécharges et ta TV en streaming, au même endroit, avec les fiches, les affiches et le suivi de ce que tu regardes.\n\nQuatre étapes rapides. Tout se change ensuite dans les Réglages (Ctrl+,)."),
        1 => Make("Où sont tes vidéos ?", Icons.Folder,
            "Strapontin surveille ces dossiers : un film ou un épisode qui y arrive apparaît tout seul, avec sa fiche. Les noms de fichiers habituels sont reconnus (Film.2019.1080p…, Série S02E03…).",
            new Reactive(() =>
            {
                var v = K.V(6);
                foreach (var f in AppSettings.Shared.Folders) v.Children.Add(K.Label(f, Icons.Folder, 13));
                var add = new Button { Content = "Ajouter un dossier…", Margin = new Thickness(0, 4, 0, 0) };
                add.Click += async (_, _) => { if (await S.PickFolder() is { } p) LibraryStore.Shared.AddFolder(p); };
                v.Children.Add(add);
                return v;
            }, Reactive.On(AppSettings.Shared, nameof(AppSettings.Folders)))),
        2 => Make("Télécharger (facultatif)", Icons.Download,
            "Strapontin peut aussi chercher un film ou une série et le télécharger sur ce PC (torrents). Il lui faut un service de recherche que tu utilises déjà (Jackett, Prowlarr…) : son adresse et sa clé, dans Réglages › Recherche.\n\nTu pourras alors choisir la version (qualité, langue, taille) sur chaque fiche, et les séries de Ma liste récupéreront seules leurs nouveaux épisodes.",
            TrackerModel.Shared.Configured ? Ready() : Link("Configurer maintenant…", "settings:indexer")),
        3 => Make("TV et streaming (facultatif)", Icons.Tv,
            "Si tu as un abonnement TV en streaming, ajoute sa playlist ou ton compte (serveur, identifiant, mot de passe) : les chaînes arrivent dans « En direct », avec le guide des programmes, et les films et séries deviennent une source « Streaming » sur leur fiche. Tes identifiants restent sur ce PC.",
            IPTVStore.Shared.Configured ? Ready() : Link("Ajouter ma TV…", "settings:iptv")),
        _ => Make("C'est prêt", Icons.Check,
            "Quelques repères :\n• « À suivre » en haut de l'Accueil reprend là où tu t'es arrêté, quelle que soit la source.\n• Sur une fiche : « Lire ▾ » (choisir la source), « + » pour Ma liste, « ⋯ » pour le reste.\n• Ctrl+F : chercher un titre, un acteur, une chaîne.\n• Dans le lecteur, la touche ? montre tous les raccourcis."),
    };

    static FrameworkElement Make(string title, string glyph, string text, UIElement? extra = null) =>
        K.V(16, Icons.Make(glyph, 34, Theme.AccentTextBrush).Align(HorizontalAlignment.Left, VerticalAlignment.Top),
            K.Text(title, 24, FontWeights.Bold), K.Text(text, 14, null, Theme.Secondary, wrap: true), extra);

    static FrameworkElement Ready() => K.Label("Déjà configuré", Icons.Check, 13, null, FicheUi.Green);

    /// Ferme l'assistant (il ne reviendra pas tout seul) et ouvre la rubrique des réglages.
    static FrameworkElement Link(string title, string route)
    {
        var b = new Button { Content = title };
        b.Click += (_, _) =>
        {
            Defaults.Set(DoneKey, true);
            Shell.CloseDialog();
            Nav.Shared.OpenRoot(route);
        };
        return b;
    }
}
