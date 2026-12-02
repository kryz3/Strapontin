namespace Strapontin.App;

/// Dossiers de l'app : données dans %LOCALAPPDATA%\Strapontin (l'équivalent d'Application Support sur Mac),
/// caches et journaux à part.
static class AppPaths
{
    public static string Data { get; } = Make(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strapontin"));
    public static string Caches { get; } = Make(Path.Combine(Data, "Caches"));
    public static string Logs { get; } = Make(Path.Combine(Data, "Logs"));

    public static string File(string name) => Path.Combine(Data, name);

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
