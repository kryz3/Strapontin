using Strapontin.Core;

namespace Strapontin.Services;

/// Valeurs de navigation : « tmdb:movie:603 » ouvre l'aperçu d'une fiche TMDb, « movie:603 » la fiche.
public static class TMDbLink
{
    public static string Value(MediaKind kind, int id) => $"tmdb:{kind.Raw()}:{id}";

    public static (MediaKind Kind, int Id)? Parse(string s)
    {
        var p = s.Split(':');
        if (p.Length != 3 || p[0] != "tmdb" || MediaKindExt.Parse(p[1]) is not { } k || !int.TryParse(p[2], out var id)) return null;
        return (k, id);
    }

    /// Clé de fiche (« movie:123 »).
    public static (MediaKind Kind, int Id)? ParseKey(string? s)
    {
        if (s == null) return null;
        var p = s.Split(':');
        if (p.Length != 2 || MediaKindExt.Parse(p[0]) is not { } k || !int.TryParse(p[1], out var id)) return null;
        return (k, id);
    }
}

/// « ep:126308:1:3 » ouvre la fiche de l'épisode.
public static class EpisodeLink
{
    public static string Value(int tmdbId, int season, int episode) => $"ep:{tmdbId}:{season}:{episode}";

    public static (int TmdbId, int Season, int Episode)? Parse(string s)
    {
        var p = s.Split(':');
        if (p.Length != 4 || p[0] != "ep" || !int.TryParse(p[1], out var id) || !int.TryParse(p[2], out var season)
            || !int.TryParse(p[3], out var e)) return null;
        return (id, season, e);
    }
}

/// La page d'une personne (acteur, réalisateur) : « person:2037 ».
public static class PersonLink
{
    public static int? Parse(string s) => s.StartsWith("person:", StringComparison.Ordinal) && int.TryParse(s[7..], out var id) ? id : null;
    public static string Value(int id) => $"person:{id}";
}
