using System.Net;
using System.Text;
using System.Web;
using Strapontin.Core;

namespace Strapontin.Core.Tests;

static class Make
{
    public static Torrent Torrent(string hash, string name, double progress = 0.4, string state = "downloading") =>
        new(hash, name, progress, state, 0, 0, 100, "/d", $"/d/{name}", 0);

    public static MediaFile File(string path) => new(path, "/s", 1, 0, FilenameParser.Parse(path));

    public static TorznabItem Item(string title, int? tmdb = null, int cat = 5000) =>
        new() { Title = title, Guid = title, Size = 1, Seeders = 20, Peers = 20, Grabs = 0, Categories = [cat], TmdbId = tmdb, DownloadFactor = 1 };
}

/// Réseau simulé : note les paramètres des requêtes et répond avec la fonction donnée.
sealed class RecordingHandler(Func<HttpRequestMessage, Dictionary<string, string>, (HttpStatusCode, string, string)> respond) : HttpMessageHandler
{
    public readonly List<Dictionary<string, string>> Queries = [];
    public readonly List<HttpRequestMessage> Requests = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var q = new Dictionary<string, string>();
        var parsed = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        foreach (var k in parsed.AllKeys) if (k != null) q[k] = parsed[k]!;
        lock (Queries) { Queries.Add(q); Requests.Add(request); }
        if (request.Content != null) await request.Content.LoadIntoBufferAsync(ct);
        var (status, type, body) = respond(request, q);
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, type), RequestMessage = request };
    }

    /// Indexeur Torznab vide, qui annonce toutes les recherches.
    public static RecordingHandler Torznab() => new((_, q) => (HttpStatusCode.OK, "application/xml", q.GetValueOrDefault("t") == "caps"
        ? """<?xml version="1.0"?><caps><searching><tv-search available="yes" supportedParams="q,season,ep,tvdbid,imdbid"/><movie-search available="yes" supportedParams="q,imdbid,tmdbid"/></searching></caps>"""
        : """<?xml version="1.0"?><rss version="2.0"><channel></channel></rss>"""));
}
