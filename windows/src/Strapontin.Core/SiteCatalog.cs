using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Strapontin.Core;

/// La liste des sites publics que décrit Prowlarr, pour en choisir un sans connaître le nom de sa définition.
/// Aucun site n'est nommé ici : tout vient du dépôt public des définitions, lu à la demande. Même logique que sur Mac.
public static class SiteCatalog
{
    public sealed record Entry(string Id, string Name, string Description, string Language, string Type)
    {
        public bool IsPublic => Type == "public";
    }

    static readonly Uri ListUrl = new("https://api.github.com/repos/Prowlarr/Indexers/contents/definitions/v11");
    static readonly string[] Keys = ["id", "name", "description", "language", "type"];

    /// L'en-tête d'une définition (ses premières lignes) : nom, description, langue, type.
    public static Entry? Header(string id, string yaml)
    {
        var v = new Dictionary<string, string>();
        foreach (var line in yaml.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(40))
        {
            if (line.Length == 0 || !char.IsLetter(line[0]) || line.IndexOf(':') is var colon && colon < 0) continue;
            var k = line[..colon];
            if (!Keys.Contains(k) || v.ContainsKey(k)) continue;
            var value = line[(colon + 1)..].Trim();
            if (value.IndexOf(" #", StringComparison.Ordinal) is var hash and >= 0) value = value[..hash].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0]) value = value[1..^1];
            v[k] = value.Replace("\\\"", "\"");
        }
        if (!v.TryGetValue("name", out var name) || !v.TryGetValue("type", out var type)) return null;
        return new Entry(v.GetValueOrDefault("id") ?? id, name, v.GetValueOrDefault("description") ?? "", v.GetValueOrDefault("language") ?? "", type);
    }

    /// Tous les sites, triés : la langue voulue, puis par nom.
    public static async Task<List<Entry>> Load(string preferredLanguage = "fr", HttpMessageHandler? handler = null,
                                               Action<double>? progress = null, CancellationToken ct = default)
    {
        using var http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler == null) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Strapontin");
        using var req = new HttpRequestMessage(HttpMethod.Get, ListUrl);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await http.SendAsync(req, ct);
        if ((int)resp.StatusCode >= 400) throw new HttpRequestException($"La liste des sites n'a pas pu être lue ({(int)resp.StatusCode}).");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var files = new List<(string Id, Uri Url)>();
        foreach (var f in doc.RootElement.EnumerateArray())
        {
            var n = f.TryGetProperty("name", out var nn) ? nn.GetString() : null;
            var u = f.TryGetProperty("download_url", out var uu) && uu.ValueKind == JsonValueKind.String ? uu.GetString() : null;
            if (n == null || !n.EndsWith(".yml") || u == null || !Uri.TryCreate(u, UriKind.Absolute, out var url)) continue;
            files.Add((n[..^4], url));
        }
        var output = new List<Entry>();
        var done = 0;
        // en-têtes seulement (les premiers Ko), quelques-uns à la fois
        using var gate = new SemaphoreSlim(32);
        var tasks = files.Select(async f =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var r = new HttpRequestMessage(HttpMethod.Get, f.Url);
                r.Headers.Range = new RangeHeaderValue(0, 3071);
                using var rr = await http.SendAsync(r, ct);
                var bytes = await rr.Content.ReadAsByteArrayAsync(ct);
                return Header(f.Id, Encoding.UTF8.GetString(bytes));
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return null; }
            finally
            {
                gate.Release();
                var d = Interlocked.Increment(ref done);
                progress?.Invoke((double)d / Math.Max(1, files.Count));
            }
        }).ToList();
        foreach (var e in await Task.WhenAll(tasks)) if (e != null) output.Add(e);
        return Sort(output, preferredLanguage);
    }

    public static List<Entry> Sort(IEnumerable<Entry> list, string preferredLanguage)
    {
        var lang = preferredLanguage.ToLowerInvariant();
        var cmp = StringComparer.Create(CultureInfo.GetCultureInfo("fr-FR"), CompareOptions.IgnoreCase);
        return [.. list.OrderBy(e => e.Language.ToLowerInvariant().StartsWith(lang) ? 0 : 1).ThenBy(e => e.Name, cmp)];
    }

    static string Fold(string s) =>
        new([.. s.ToLowerInvariant().Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)]);

    /// Filtre de la recherche : nom, description, nom de la définition, langue.
    public static List<Entry> Filter(IEnumerable<Entry> list, string query)
    {
        var q = Fold(query.Trim());
        if (q.Length == 0) return [.. list];
        return [.. list.Where(e => new[] { e.Name, e.Id, e.Description, e.Language }.Any(x => Fold(x).Contains(q)))];
    }
}
