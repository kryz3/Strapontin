using System.Reflection;
using Strapontin.Core;

namespace Strapontin.Services;

/// Clés fournies au moment de la compilation, jamais écrites dans le code.
///
/// La CI (ou une compilation locale) les passe en propriétés MSBuild ; elles finissent en métadonnées de
/// l'assembly. Pendant le développement, les variables d'environnement servent de repli. Une clé saisie dans
/// les réglages passe toujours avant.
public static class Secrets
{
    static readonly Dictionary<string, string> Meta = (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(Secrets).Assembly).GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(a => a.Value != null).GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.First().Value!);

    static string? M(string key) => Meta.TryGetValue(key, out var v) && v.Trim().Length > 0 ? v.Trim() : null;
    static string Env(string name) => Environment.GetEnvironmentVariable(name)?.Trim() ?? "";

    public static string TMDbKey => M("StrapontinTMDbKey") ?? Env("TMDB_API_KEY");

    /// Brouillée (même brouillage que le Mac) pour ne pas apparaître telle quelle dans l'exe.
    public static string OpenSubtitlesKey => (M("StrapontinOpenSubtitlesKeyX") is { } x ? Scramble.Decode(x)?.Trim() : null) is { Length: > 0 } k
        ? k : Env("OPENSUBTITLES_API_KEY");

    /// Dépôt GitHub des releases (« propriétaire/nom ») ; absent = mises à jour intégrées éteintes.
    public static string? FeedRepository => M("StrapontinFeedRepository");
    /// Clé publique ECDSA P-256 (SubjectPublicKeyInfo, base64) qui signe les mises à jour (voir UpdateFeed).
    public static string? UpdatePublicKey => M("StrapontinUpdateKey");

    /// Indexeur de la copie personnelle (jamais dans une release publique).
    public static (string? Url, string? Path, string? Key) Indexer =>
        (M("StrapontinIndexerURL"), M("StrapontinIndexerPath"), M("StrapontinIndexerKey"));

    /// Sites publics à brancher au premier lancement (noms de définitions Prowlarr séparés par des virgules), copie
    /// personnelle seulement ; DEFAULT_SITES dans l'environnement sert de repli pendant le développement.
    public static IReadOnlyList<string> DefaultSites =>
        (M("StrapontinDefaultSites") ?? Env("DEFAULT_SITES"))
        .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
}
