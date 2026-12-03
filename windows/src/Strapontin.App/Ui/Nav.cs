namespace Strapontin.App.Ui;

/// Onglets de la barre du haut, façon Apple TV : une pastille qui flotte sur les images.
enum TopTab { Search, Home, Movies, Shows, ForYou, MyList, Live, Downloads }

static class TopTabs
{
    public static string Title(this TopTab t) => t switch
    {
        TopTab.Search => "Recherche",
        TopTab.Home => "Accueil",
        TopTab.Movies => "Films",
        TopTab.Shows => "Séries",
        TopTab.ForYou => "Pour toi",
        TopTab.MyList => "Ma liste",
        TopTab.Live => "En direct",
        _ => "En téléchargement",
    };

    public static TopTab? Parse(string s) => Enum.GetValues<TopTab>().Cast<TopTab?>().FirstOrDefault(t => t!.Value.Title() == s);
}

/// La navigation de la fenêtre principale : un onglet, et la pile des pages ouvertes par-dessus (fiches, grilles…).
/// Les pages sont désignées par une chaîne, comme sur Mac (« movie:603 », « tmdb:tv:1396 », « all:movie »…).
sealed class Nav : Observable
{
    public static Nav Shared { get; } = new();

    TopTab tab = TopTab.Home;
    readonly List<string> stack = [];

    public TopTab Tab => tab;
    public IReadOnlyList<string> Stack => stack;
    /// Texte de la recherche, gardé quand on revient d'une fiche.
    string search = "";
    public string Search { get => search; set => Set(ref search, value); }

    /// Ctrl+F ou la loupe : le curseur dans le champ de recherche.
    public event Action? FocusSearch;
    /// « Aide › Assistant de démarrage ».
    public event Action? ShowWelcome;

    public void Select(TopTab t)
    {
        var changed = t != tab || stack.Count > 0;
        tab = t;
        stack.Clear();
        if (changed) { Raise(nameof(Tab)); Raise(nameof(Stack)); }
        if (t == TopTab.Search) UiThread.After(TimeSpan.FromMilliseconds(50), () => FocusSearch?.Invoke());
    }

    /// Une page par-dessus la page actuelle (le retour y revient).
    public void Open(string route)
    {
        if (stack.Count > 0 && stack[^1] == route) return;
        stack.Add(route);
        Raise(nameof(Stack));
    }

    /// Une page depuis le menu ou la barre : elle remplace la pile.
    public void OpenRoot(string route)
    {
        stack.Clear();
        stack.Add(route);
        Raise(nameof(Stack));
    }

    public bool Back()
    {
        if (stack.Count == 0) return false;
        stack.RemoveAt(stack.Count - 1);
        Raise(nameof(Stack));
        return true;
    }

    /// Aller à une page depuis un menu ou un raccourci : un onglet par son nom, « welcome », ou une page.
    public void GoTo(string target)
    {
        if (target == "welcome") { ShowWelcome?.Invoke(); return; }
        if (TopTabs.Parse(target) is { } t) Select(t);
        else OpenRoot(target);
    }
}
