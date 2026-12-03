using System.Text.Json.Serialization;

namespace Strapontin.Core;

public enum MediaKind { Movie, Tv }

public enum MatchState { Pending, Matched, NotFound, Manual }

public static class MediaKindExt
{
    /// « movie » / « tv », comme les chemins de l'API TMDb et les clés des fiches.
    public static string Raw(this MediaKind k) => k == MediaKind.Movie ? "movie" : "tv";

    public static MediaKind? Parse(string? s) => s switch
    {
        "movie" => MediaKind.Movie,
        "tv" => MediaKind.Tv,
        _ => null,
    };
}

/// Un fichier vidéo trouvé sur le disque.
public sealed class MediaFile
{
    [JsonIgnore] public string Id => Path;
    public string Path { get; set; } = "";
    public string Folder { get; set; } = "";
    public long Size { get; set; }
    public double Mtime { get; set; }
    public double Added { get; set; }

    public bool IsEpisode { get; set; }
    public string GuessTitle { get; set; } = "";
    public int? GuessYear { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public string? Quality { get; set; }

    public string? MediaKey { get; set; }
    public MatchState MatchState { get; set; } = MatchState.Pending;
    public string? EpisodeTitle { get; set; }
    public string? EpisodeOverview { get; set; }
    public string? StillPath { get; set; }

    public double Position { get; set; }
    public double Duration { get; set; }
    public bool Watched { get; set; }
    public double? LastPlayed { get; set; }

    public MediaFile() { }

    public MediaFile(string path, string folder, long size, double mtime, ParsedName parsed)
    {
        Path = path;
        Folder = folder;
        Size = size;
        Mtime = mtime;
        Added = Clock.Now;
        IsEpisode = parsed.IsEpisode;
        GuessTitle = parsed.Title;
        GuessYear = parsed.Year;
        Season = parsed.Season;
        Episode = parsed.Episode;
        Quality = parsed.Quality;
    }

    [JsonIgnore] public string FileName => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public MediaKind Kind => IsEpisode ? MediaKind.Tv : MediaKind.Movie;
    [JsonIgnore] public bool InProgress => Position > 0 && !Watched;

    public MediaFile Clone() => (MediaFile)MemberwiseClone();
}

/// Une fiche TMDb (film ou série).
public sealed class Media
{
    [JsonIgnore] public string Id => Key;
    [JsonIgnore] public string Key => $"{Kind.Raw()}:{TmdbId}";
    public int TmdbId { get; set; }
    public MediaKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? Overview { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public string? ImdbId { get; set; }
    /// Séries : identifiant TheTVDB (recherche la plus fiable pour une série sur un indexeur).
    public int? TvdbId { get; set; }
    public double? Rating { get; set; }
    public string? ImdbRating { get; set; }
    public List<string> Genres { get; set; } = [];
    public int? Runtime { get; set; }
    public string? Tagline { get; set; }
    /// Séries : nombre de saisons (TMDb).
    public int? SeasonCount { get; set; }
    public string? LogoPath { get; set; }
    public List<CastMember>? Cast { get; set; }
    public string? Certification { get; set; }

    public Media() { }
    public Media(int tmdbId, MediaKind kind, string title) { TmdbId = tmdbId; Kind = kind; Title = title; }

    public static string MakeKey(MediaKind kind, int id) => $"{kind.Raw()}:{id}";
}

public sealed record CastMember(int Id, string Name, string? Character, string? ProfilePath);

public sealed class EpisodeInfo
{
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public string? StillPath { get; set; }
    /// « aaaa-mm-jj »
    public string? AirDate { get; set; }
    public int? Runtime { get; set; }
    public double? Rating { get; set; }
    public List<string>? Directors { get; set; }
    public List<string>? Writers { get; set; }

    public EpisodeInfo() { }
    public EpisodeInfo(string? name, string? overview, string? stillPath) { Name = name; Overview = overview; StillPath = stillPath; }
}

/// Une entrée de la bibliothèque : une fiche et ses fichiers, ou un groupe de fichiers non identifiés.
public sealed class LibraryItem
{
    public string Id { get; init; } = "";
    public Media? Media { get; init; }
    public List<MediaFile> Files { get; init; } = [];

    public MediaKind Kind => Media?.Kind ?? (Files.FirstOrDefault()?.Kind ?? MediaKind.Movie);
    public string Title => Media?.Title ?? Files.FirstOrDefault()?.GuessTitle ?? "?";
    public int? Year => Media?.Year ?? Files.FirstOrDefault()?.GuessYear;
    public double Added => Files.Count == 0 ? 0 : Files.Max(f => f.Added);
    public double LastPlayed => Files.Select(f => f.LastPlayed ?? 0).DefaultIfEmpty(0).Max();
    public bool AllWatched => Files.Count > 0 && Files.All(f => f.Watched);
    public bool InProgress => Files.Any(f => f.InProgress);
    public string? BestQuality => Files.Select(f => f.Quality).OfType<string>().OrderBy(q => q.Length).LastOrDefault();

    /// Prochain épisode à voir (ou le film).
    public MediaFile? NextUp => Files.FirstOrDefault(f => !f.Watched) ?? Files.FirstOrDefault();
    public MediaFile? ResumeTarget => Files.Where(f => f.InProgress).OrderBy(f => f.LastPlayed ?? 0).LastOrDefault();

    public static List<LibraryItem> Build(IEnumerable<MediaFile> files, IReadOnlyDictionary<string, Media> media)
    {
        var groups = new Dictionary<string, List<MediaFile>>();
        foreach (var f in files)
        {
            string key;
            if (f.MediaKey is { } mk && media.ContainsKey(mk)) key = mk;
            else
            {
                var y = f.IsEpisode ? "" : (f.GuessYear ?? 0).ToString();
                key = $"u:{f.Kind.Raw()}:{f.GuessTitle.ToLowerInvariant()}:{y}";
            }
            if (!groups.TryGetValue(key, out var l)) groups[key] = l = [];
            l.Add(f);
        }
        return groups.Select(kv =>
        {
            var sorted = kv.Value.OrderBy(f => f.Season ?? 0).ThenBy(f => f.Episode ?? 0)
                .ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
            return new LibraryItem { Id = kv.Key, Media = media.GetValueOrDefault(kv.Key), Files = sorted };
        }).ToList();
    }

    /// Entrées qui ont changé d'identifiant d'une construction à l'autre (fiche corrigée, fichier enfin identifié,
    /// téléchargement rattaché) : ancien id → nouvel id. Une page ouverte sur l'ancien id suit ainsi la nouvelle fiche
    /// au lieu d'afficher « introuvable ». Une entrée disparue sans successeur (supprimée) n'a pas de redirection.
    public static Dictionary<string, string> Redirects(IEnumerable<LibraryItem> old, IEnumerable<LibraryItem> @new)
    {
        var newList = @new.ToList();
        var newIds = newList.Select(i => i.Id).ToHashSet();
        var owner = new Dictionary<string, string>();
        foreach (var i in newList) foreach (var f in i.Files) owner[f.Path] = i.Id;
        var outp = new Dictionary<string, string>();
        foreach (var i in old.Where(i => !newIds.Contains(i.Id)))
        {
            // le successeur le plus probable : celui qui a récupéré le plus de fichiers
            var best = i.Files.Select(f => owner.GetValueOrDefault(f.Path)).OfType<string>()
                .GroupBy(x => x).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
            if (best != null) outp[i.Id] = best;
        }
        return outp;
    }
}

/// Horloge en secondes depuis 1970 (comme `Date().timeIntervalSince1970` côté Mac).
public static class Clock
{
    public static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public static DateTimeOffset ToDate(double s) => DateTimeOffset.FromUnixTimeMilliseconds((long)(s * 1000));
}
