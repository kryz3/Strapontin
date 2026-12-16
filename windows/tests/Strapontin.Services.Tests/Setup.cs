using System.Runtime.CompilerServices;
using Strapontin.Core;

// Les modèles partagés (bibliothèque, réglages) ne sont pas faits pour plusieurs fils : les classes de test passent l'une après l'autre.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Strapontin.Services.Tests;

/// Un dossier de données jetable, avant le premier accès aux modèles partagés (bibliothèque, réglages…).
static class Setup
{
    public static readonly string Home = Path.Combine(Path.GetTempPath(), "strapontin-tests-" + Guid.NewGuid().ToString("N"));

    public const string Episode1 = "/series/Serie.S01E01.mkv";
    public const string Episode2 = "/series/Serie.S01E02.mkv";
    public const string Movie = "/films/Film.2001.mkv";

    /// Épisodes 1 et 2 de « Essai » (vraie vidéo), s'il y en a.
    public static readonly List<string> Videos = [];

    [ModuleInitializer]
    internal static void Init()
    {
        Directory.CreateDirectory(Home);
        Environment.SetEnvironmentVariable("STRAPONTIN_HOME", Home);
        MediaFile Ep(string path, int e) => new()
        {
            Path = path, Folder = "/series", Size = 1000 + e, IsEpisode = true, GuessTitle = "Serie", Season = 1, Episode = e,
            EpisodeTitle = e == 1 ? "Le début" : null, Position = e == 1 ? 600 : 0,
        };
        var files = new List<MediaFile>
        {
            Ep(Episode1, 1), Ep(Episode2, 2),
            new() { Path = Movie, Folder = "/films", Size = 5000, GuessTitle = "Film", GuessYear = 2001 },
        };
        // vraie vidéo d'essai (CI Windows) : deux épisodes d'une autre série, pour la séance de lecture
        if (Environment.GetEnvironmentVariable("STRAPONTIN_TEST_VIDEO") is { Length: > 0 } video && File.Exists(video))
        {
            for (var e = 1; e <= 2; e++)
            {
                var path = Path.Combine(Home, $"Essai.S01E0{e}.mkv");
                File.Copy(video, path, overwrite: true);
                files.Add(new MediaFile
                {
                    Path = path, Folder = Home, Size = new FileInfo(path).Length, IsEpisode = true, GuessTitle = "Essai", Season = 1, Episode = e,
                });
                Videos.Add(path);
            }
        }
        File.WriteAllText(Path.Combine(Home, "library.json"), Json.Serialize(new { Files = files, Media = new List<Media>() }));
    }
}
