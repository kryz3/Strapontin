using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Strapontin.Core;

/// Sous-titres en ligne (OpenSubtitles.com, API REST officielle, clé gratuite) : recherche par identifiant TMDb (film,
/// ou série + saison + épisode), sinon par titre ; téléchargement du fichier choisi.
public sealed record SubtitleResult(int Id, string Language, string Release, int Downloads, bool HearingImpaired, bool MachineTranslated);

public sealed class OpenSubtitlesException(string message) : Exception(message)
{
    public static OpenSubtitlesException Http(int c) => c is 401 or 403
        ? new("clé OpenSubtitles refusée") : new($"OpenSubtitles a répondu {c}");
    public static OpenSubtitlesException Quota() => new("quota de téléchargements du jour atteint chez OpenSubtitles");
    public static OpenSubtitlesException NoLink() => new("OpenSubtitles n'a pas donné de fichier");
}

public sealed class OpenSubtitlesClient(string apiKey, string userAgent = "Strapontin v0.1")
{
    const string Base = "https://api.opensubtitles.com/api/v1";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    HttpRequestMessage Request(string url, HttpMethod? method = null, string? body = null)
    {
        var r = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        r.Headers.TryAddWithoutValidation("Api-Key", apiKey);
        r.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return r;
    }

    /// Recherche : `tmdbId` pour un film, `parentTmdbId` + saison + épisode pour un épisode, sinon `query`.
    public async Task<List<SubtitleResult>> Search(IReadOnlyList<string> languages, int? tmdbId = null, int? parentTmdbId = null,
                                                   int? season = null, int? episode = null, string? query = null)
    {
        var items = new List<(string, string)> { ("languages", string.Join(",", languages)) };
        if (parentTmdbId is { } p)
        {
            items.Add(("parent_tmdb_id", p.ToString()));
            if (season is { } s) items.Add(("season_number", s.ToString()));
            if (episode is { } e) items.Add(("episode_number", e.ToString()));
        }
        else if (tmdbId is { } t) items.Add(("tmdb_id", t.ToString()));
        else if (query is { } q) items.Add(("query", q));
        // l'API préfère les paramètres triés (cache)
        var qs = string.Join("&", items.OrderBy(i => i.Item1, StringComparer.Ordinal).Select(i => $"{i.Item1}={Uri.EscapeDataString(i.Item2)}"));
        using var req = Request($"{Base}/subtitles?{qs}");
        using var resp = await Http.SendAsync(req);
        if ((int)resp.StatusCode != 200) throw OpenSubtitlesException.Http((int)resp.StatusCode);
        return Rank(ParseSearch(await resp.Content.ReadAsStringAsync()), languages);
    }

    /// Le fichier choisi : son contenu (SRT le plus souvent) et son nom.
    public async Task<(byte[] Data, string FileName)> Download(int fileId)
    {
        using var req = Request($"{Base}/download", HttpMethod.Post, new JsonObject { ["file_id"] = fileId }.ToJsonString());
        using var resp = await Http.SendAsync(req);
        var code = (int)resp.StatusCode;
        if (code == 406) throw OpenSubtitlesException.Quota();
        if (code != 200) throw OpenSubtitlesException.Http(code);
        var j = Json.ParseNode(await resp.Content.ReadAsStringAsync());
        if (j.Str("link") is not { } link || !Uri.TryCreate(link, UriKind.Absolute, out var u)) throw OpenSubtitlesException.NoLink();
        var file = await Http.GetByteArrayAsync(u);
        return (file, j.Str("file_name") ?? $"{fileId}.srt");
    }

    public static List<SubtitleResult> ParseSearch(string data)
    {
        if (Json.ParseNode(data) is not JsonObject root) return [];
        return root.Objs("data").Select(item =>
        {
            var a = item.Obj("attributes");
            var file = a.Objs("files").FirstOrDefault();
            if (a == null || file.Int("file_id") is not { } id) return null;
            return new SubtitleResult(id, a.Str("language") ?? "?", a.Str("release") ?? file.Str("file_name") ?? "",
                                      a.Int("download_count") ?? 0, a.Bool("hearing_impaired") ?? false,
                                      (a.Bool("machine_translated") ?? false) || (a.Bool("ai_translated") ?? false));
        }).OfType<SubtitleResult>().ToList();
    }

    /// Langue préférée d'abord, puis traductions humaines, puis les plus téléchargés.
    public static List<SubtitleResult> Rank(IEnumerable<SubtitleResult> list, IReadOnlyList<string> languages)
    {
        int Li(SubtitleResult r) { var i = languages.ToList().IndexOf(r.Language); return i < 0 ? int.MaxValue : i; }
        return list.OrderBy(Li).ThenBy(r => r.MachineTranslated ? 1 : 0).ThenByDescending(r => r.Downloads).ToList();
    }
}
