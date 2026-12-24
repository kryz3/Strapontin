using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Strapontin.Core;

/// Sous-titres en ligne (OpenSubtitles.com, API REST officielle, clé gratuite) : recherche par identifiant TMDb (film,
/// ou série + saison + épisode), sinon par titre, et par empreinte du fichier ; téléchargement du fichier choisi.
/// `HashMatch` : envoyé pour exactement ce fichier ; `Similarity` : ressemblance du nom de release avec la vidéo ;
/// `Fps` : cadence pour laquelle il a été fait, si l'API la donne.
public sealed record SubtitleResult(int Id, string Language, string Release, int Downloads, bool HearingImpaired, bool MachineTranslated,
                                    bool HashMatch = false, double Similarity = 0, double? Fps = null);

public sealed class OpenSubtitlesException(string message, bool isQuota = false, DateTimeOffset? resetAt = null) : Exception(message)
{
    public bool IsQuota { get; } = isQuota;
    /// Quand le quota repart (si l'API le dit).
    public DateTimeOffset? ResetAt { get; } = resetAt;

    public static OpenSubtitlesException Http(int c) => c is 401 or 403
        ? new("clé ou connexion OpenSubtitles refusée") : new($"OpenSubtitles a répondu {c}");
    public static OpenSubtitlesException Quota(DateTimeOffset? reset) => new(
        reset is { } d ? $"quota OpenSubtitles atteint pour aujourd'hui — reprise à {d.ToLocalTime():HH:mm}" : "quota OpenSubtitles atteint pour aujourd'hui",
        true, reset);
    public static OpenSubtitlesException NoLink() => new("OpenSubtitles n'a pas donné de fichier");
    public static OpenSubtitlesException Login(string m) => new(m);
}

public sealed class OpenSubtitlesClient(string apiKey, string userAgent = "Strapontin v0.1", string? token = null)
{
    const string Base = "https://api.opensubtitles.com/api/v1";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// Jeton de connexion (compte OpenSubtitles) : sans lui, 5 téléchargements par jour ; avec, ceux du compte.
    public string? Token { get; set; } = token;

    HttpRequestMessage Request(string url, HttpMethod? method = null, string? body = null, bool auth = true)
    {
        var r = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        r.Headers.TryAddWithoutValidation("Api-Key", apiKey);
        r.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (auth && Token is { Length: > 0 } t) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return r;
    }

    /// Connexion à un compte (POST /login) : le jeton, et le nombre de téléchargements permis par jour.
    public async Task<(string Token, int? Allowed)> Login(string username, string password)
    {
        using var req = Request($"{Base}/login", HttpMethod.Post,
            new JsonObject { ["username"] = username, ["password"] = password }.ToJsonString(), auth: false);
        using var resp = await Http.SendAsync(req);
        var code = (int)resp.StatusCode;
        var j = Json.ParseNode(await resp.Content.ReadAsStringAsync());
        if (code is 401 or 400) throw OpenSubtitlesException.Login("identifiant ou mot de passe OpenSubtitles refusé");
        if (code == 429) throw OpenSubtitlesException.Login("trop de connexions d'affilée, réessaie dans une minute");
        if (code != 200 || j.Str("token") is not { Length: > 0 } tok)
            throw OpenSubtitlesException.Login(j.Str("message") ?? $"connexion impossible ({code})");
        var user = j.Obj("user");
        return (tok, user.Int("allowed_downloads") ?? (int.TryParse(user.Str("allowed_downloads"), out var a) ? a : null));
    }

    static string Query(IEnumerable<(string, string)> items) =>
        // l'API préfère les paramètres triés (cache)
        string.Join("&", items.OrderBy(i => i.Item1, StringComparer.Ordinal).Select(i => $"{i.Item1}={Uri.EscapeDataString(i.Item2)}"));

    /// Recherche : `tmdbId` pour un film, `parentTmdbId` + saison + épisode pour un épisode, sinon `query`.
    public async Task<List<SubtitleResult>> Search(IReadOnlyList<string> languages, int? tmdbId = null, int? parentTmdbId = null,
                                                   int? season = null, int? episode = null, string? query = null,
                                                   IReadOnlyList<string>? videoNames = null)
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
        using var req = Request($"{Base}/subtitles?{Query(items)}");
        using var resp = await Http.SendAsync(req);
        if ((int)resp.StatusCode != 200) throw OpenSubtitlesException.Http((int)resp.StatusCode);
        return Rank(ParseSearch(await resp.Content.ReadAsStringAsync()), languages, videoNames);
    }

    /// Recherche par empreinte seule : les sous-titres envoyés pour ce fichier précis.
    public async Task<List<SubtitleResult>> SearchHash(string moviehash, IReadOnlyList<string> languages)
    {
        using var req = Request($"{Base}/subtitles?{Query([("languages", string.Join(",", languages)), ("moviehash", moviehash)])}");
        using var resp = await Http.SendAsync(req);
        if ((int)resp.StatusCode != 200) throw OpenSubtitlesException.Http((int)resp.StatusCode);
        return ParseSearch(await resp.Content.ReadAsStringAsync(), hashSearch: true);
    }

    /// Les résultats par titre, enrichis de ceux trouvés par empreinte (marqués), puis triés.
    public static List<SubtitleResult> Merge(IEnumerable<SubtitleResult> main, IEnumerable<SubtitleResult> hashed, IReadOnlyList<string> languages,
                                             IReadOnlyList<string>? videoNames = null, double? videoFps = null)
    {
        var h = hashed.ToList();
        var matched = h.Where(r => r.HashMatch).Select(r => r.Id).ToHashSet();
        var all = main.Select(r => matched.Contains(r.Id) ? r with { HashMatch = true } : r).ToList();
        var known = all.Select(r => r.Id).ToHashSet();
        all.AddRange(h.Where(r => r.HashMatch && !known.Contains(r.Id)));
        return Rank(all, languages, videoNames, videoFps);
    }

    /// Réponse de /download (réussie ou quota atteint).
    public sealed record DownloadInfo(string? Link, string? FileName, int? Remaining, DateTimeOffset? ResetAt, string? Message);

    public static DownloadInfo ParseDownload(string data)
    {
        var j = Json.ParseNode(data);
        DateTimeOffset? reset = DateTimeOffset.TryParse(j.Str("reset_time_utc"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        var remaining = j.Int("remaining") ?? (int.TryParse(j.Str("remaining"), out var r) ? r : null);
        return new DownloadInfo(j.Str("link"), j.Str("file_name"), remaining, reset, j.Str("message"));
    }

    /// Le fichier choisi : son contenu, son nom, et les téléchargements qui restent aujourd'hui.
    public async Task<(byte[] Data, string FileName, int? Remaining, DateTimeOffset? ResetAt)> Download(int fileId)
    {
        using var req = Request($"{Base}/download", HttpMethod.Post, new JsonObject { ["file_id"] = fileId }.ToJsonString());
        using var resp = await Http.SendAsync(req);
        var code = (int)resp.StatusCode;
        var info = ParseDownload(await resp.Content.ReadAsStringAsync());
        if (code == 406 || (code == 200 && info.Link == null && info.Remaining is <= 0)) throw OpenSubtitlesException.Quota(info.ResetAt);
        if (code != 200) throw OpenSubtitlesException.Http(code);
        if (info.Link is not { } link || !Uri.TryCreate(link, UriKind.Absolute, out var u)) throw OpenSubtitlesException.NoLink();
        var file = await Http.GetByteArrayAsync(u);
        return (file, info.FileName ?? $"{fileId}.srt", info.Remaining, info.ResetAt);
    }

    /// `hashSearch` : réponse d'une recherche par empreinte ; un résultat compte comme « fait pour ce fichier » sauf si
    /// l'API dit le contraire (`moviehash_match` à false).
    public static List<SubtitleResult> ParseSearch(string data, bool hashSearch = false)
    {
        if (Json.ParseNode(data) is not JsonObject root) return [];
        return root.Objs("data").Select(item =>
        {
            var a = item.Obj("attributes");
            var file = a.Objs("files").FirstOrDefault();
            if (a == null || file.Int("file_id") is not { } id) return null;
            return new SubtitleResult(id, a.Str("language") ?? "?", a.Str("release") ?? file.Str("file_name") ?? "",
                                      a.Int("download_count") ?? 0, a.Bool("hearing_impaired") ?? false,
                                      (a.Bool("machine_translated") ?? false) || (a.Bool("ai_translated") ?? false),
                                      HashMatch: a.Bool("moviehash_match") ?? hashSearch,
                                      Fps: a.Dbl("fps") is > 1 and var f ? f : null);
        }).OfType<SubtitleResult>().ToList();
    }

    /// Langue préférée d'abord, puis ceux faits pour ce fichier, puis traductions humaines, puis même cadence que la
    /// vidéo, puis la release la plus proche (par paliers entiers), puis les plus téléchargés.
    public static List<SubtitleResult> Rank(IEnumerable<SubtitleResult> list, IReadOnlyList<string> languages,
                                            IReadOnlyList<string>? videoNames = null, double? videoFps = null)
    {
        var langs = languages.ToList();
        int Li(SubtitleResult r) { var i = langs.IndexOf(r.Language); return i < 0 ? int.MaxValue : i; }
        bool SameFps(SubtitleResult r) => videoFps is { } v && r.Fps is { } f && SubtitleAligner.Ratio(f, v) == 1;
        return list.Select(r => r with { Similarity = ReleaseSimilarity.Score(r.Release, videoNames ?? []) })
            .OrderBy(Li).ThenBy(r => r.HashMatch ? 0 : 1).ThenBy(r => r.MachineTranslated ? 1 : 0).ThenBy(r => SameFps(r) ? 0 : 1)
            .ThenByDescending(r => Math.Floor(r.Similarity)).ThenByDescending(r => r.Downloads).ToList();
    }
}
