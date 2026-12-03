using Microsoft.UI.Xaml;

namespace Strapontin.App.Ui;

// Pages pas encore portées (fichier provisoire, retiré à mesure que chaque page arrive).
static partial class Pages
{
    static FrameworkElement Todo(string name) => KCards.Unavailable(name, Icons.Warning, "Cette page arrive.").Pad(0, 160, 0, 0);
    public static FrameworkElement Search() => Todo("Recherche");
    public static FrameworkElement ForYou() => Todo("Pour toi");
    public static FrameworkElement Live() => Todo("En direct");
    public static FrameworkElement Genre(MediaKind k, int id) => Todo("Genre");
    public static FrameworkElement Episode(int t, int s, int e) => Todo("Épisode");
    public static FrameworkElement Fiche(MediaKind k, int id) => Todo("Fiche");
    public static FrameworkElement Person(int id) => Todo("Personne");
    public static FrameworkElement Tracker() => Todo("Indexeur");
    public static FrameworkElement LiveGroup(string g) => Todo("Groupe");
    public static FrameworkElement VodDetail(string id) => Todo("VOD");
    public static FrameworkElement History() => Todo("Historique");
    public static FrameworkElement Storage() => Todo("Stockage");
    public static FrameworkElement Settings(string? section) => Todo("Réglages");
    public static FrameworkElement Detail(string id) => Todo("Fiche");
}

static class PersonLink
{
    public static int? Parse(string s) => s.StartsWith("person:", StringComparison.Ordinal) && int.TryParse(s[7..], out var id) ? id : null;
    public static string Value(int id) => $"person:{id}";
}

sealed class AppUpdater
{
    public static AppUpdater Shared { get; } = new();
    public static bool Available => false;
    public void CheckForUpdates() { }
}
