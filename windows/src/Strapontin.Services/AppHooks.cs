namespace Strapontin.Services;

/// Ce que les modèles demandent à l'interface sans la connaître : notification, ouvrir une page, lire.
/// L'app WinUI les branche au démarrage ; sans interface (tests, lignes de commande) ils ne font rien.
public static class AppHooks
{
    /// « Dune est prêt » : titre, détail (« S02E03 »), fiche à ouvrir au clic.
    public static Action<string, string?, string?>? Notify { get; set; }
    /// Ouvre une page : clé de fiche (« movie:603 »), « ep:… », « history », « storage »…
    public static Action<string>? Open { get; set; }
    /// Précharge une image distante (grand fond de la carte suivante…).
    public static Action<string>? PrefetchImage { get; set; }
}

/// Copie d'essai : une instance isolée pilotée par la CI (captures d'écran, scénarios). Inerte sans STRAPONTIN_ESSAI.
public static class Essai
{
    public static bool Enabled => Environment.GetEnvironmentVariable("STRAPONTIN_ESSAI") is { Length: > 0 };

    /// Indexeur factice local (copie d'essai seulement) : les essais de « Télécharger » ne touchent jamais un vrai indexeur.
    public static string? FakeTracker =>
        Enabled && Environment.GetEnvironmentVariable("STRAPONTIN_ESSAI_TORZNAB") is { } b && b.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) ? b : null;

    /// Essai du vrai rendu ; sinon le lecteur d'essai n'a pas de fenêtre vidéo.
    public static bool RealRendering => Environment.GetEnvironmentVariable("STRAPONTIN_ESSAI_RENDU") is { Length: > 0 };

    /// Options mpv de la copie d'essai : pas de son.
    public static IReadOnlyList<(string, string)> PlayerOptions => [("ao", "null")];

    public static void Say(string line)
    {
        if (!Enabled) return;
        Console.WriteLine("ESSAI " + line);
        try { File.AppendAllText(Path.Combine(AppPaths.Logs, "essai.log"), DateTime.Now.ToString("HH:mm:ss ") + line + Environment.NewLine); }
        catch (IOException) { }
    }
}

/// Petit secret local (clé API, mot de passe du moteur) : un fichier dans le dossier de l'app, lisible par
/// l'utilisateur seul (le dossier %LOCALAPPDATA% n'est ouvert qu'à son compte).
public static class SecretFile
{
    public static void Write(string value, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (IOException) { }
    }

    public static string? Read(string path)
    {
        try { return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } s ? s : null; }
        catch (IOException) { return null; }
    }
}
