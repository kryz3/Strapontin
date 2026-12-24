namespace Strapontin.Services;

/// Dossiers de l'app : données dans %LOCALAPPDATA%\Strapontin (l'équivalent d'Application Support sur Mac),
/// caches et journaux à part.
public static class AppPaths
{
    /// STRAPONTIN_HOME : un autre dossier (tests, copie d'essai), pour ne jamais toucher aux données de l'utilisateur.
    public static string Data { get; } = Make(Environment.GetEnvironmentVariable("STRAPONTIN_HOME") is { Length: > 0 } h ? h
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strapontin"));
    public static string Caches { get; } = Make(Path.Combine(Data, "Caches"));
    public static string Logs { get; } = Make(Path.Combine(Data, "Logs"));

    public static string File(string name) => Path.Combine(Data, name);
    public static string Cache(string name) => Path.Combine(Caches, name);

    /// Dossier Téléchargements de l'utilisateur.
    public static string Downloads
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Downloads");
        }
    }

    /// Dossiers surveillés par défaut : Vidéos\Films et Vidéos\Séries.
    public static string[] DefaultFolders
    {
        get
        {
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (videos.Length == 0) videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
            return [Path.Combine(videos, "Films"), Path.Combine(videos, "Séries")];
        }
    }

    static string Make(string p)
    {
        try { Directory.CreateDirectory(p); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return p;
    }
}
