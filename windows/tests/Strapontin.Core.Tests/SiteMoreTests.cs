using System.Net;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Noms des sites publics français, modèles de définition plus riches (parenthèses, constantes, plusieurs pages),
/// API JSON, liste des sites, titre français d'un film. Mêmes données inventées que les tests Mac.
public class SiteMoreTests
{
    [Fact]
    public void FrenchSeasonNames()
    {
        var i = ReleaseInfo.Parse("How I Met Your Mother - Saison 3 FRENCH HDTV");
        Assert.Equal("How I Met Your Mother", i.Title);
        Assert.Equal(3, i.Season);
        Assert.Null(i.Episode);
        Assert.True(i.IsSeasonPack);
        Assert.Equal(ReleaseLanguage.French, i.Language);
        i = ReleaseInfo.Parse("Serie Exemple Saison 2 Episode 4 VOSTFR");
        Assert.Equal("Serie Exemple", i.Title);
        Assert.Equal(2, i.Season);
        Assert.Equal(4, i.Episode);
        Assert.False(i.IsSeasonPack);
        // les noms habituels ne changent pas
        Assert.Equal(3, ReleaseInfo.Parse("How.I.Met.Your.Mother.S03.MULTi.1080p.WEB.x264-GRP").Season);
        Assert.Null(ReleaseInfo.Parse("Seasons.Of.Love.2020.1080p.WEB-X").Season);
    }

    [Fact]
    public void FrenchSeasonPackMatchesTheShow()
    {
        var f = new Follow(new Media(1100, MediaKind.Tv, "How I Met Your Mother") { Year = 2005 });
        var it = new TorznabItem { Title = "How I Met Your Mother - Saison 3 FRENCH HDTV", Guid = "x", Size = 1, Categories = [5000] };
        Assert.True(AutoGrab.Matches(it, f));
    }

    [Fact]
    public void TemplateExpressions()
    {
        var v = new Dictionary<string, string> { ["Keywords"] = "dune", ["Config.disablesort"] = "false", ["Config.sort"] = "time", ["Result.a"] = "", ["Result.b"] = "B" };
        const string t = "{{ if and (.Keywords) (eq .Config.disablesort .False) }}sort-{{ else }}{{ end }}search/{{ .Keywords }}/{{ .Config.sort }}/1/";
        Assert.Equal("sort-search/dune/time/1/", SiteTemplate.Render(t, v));
        Assert.Equal("B", SiteTemplate.Render("{{ or .Result.a .Result.b }}", v));
        Assert.Equal("vide", SiteTemplate.Render("{{ if not .Result.a }}vide{{ end }}", v));
        Assert.Equal("tr", SiteTemplate.Render("tr{{ if .Config.uploader }}:x{{ else }}{{ end }}", v));
    }

    const string PagesYaml = """
    id: site-pages
    name: Site pages
    requestDelay: 0
    links:
      - https://pages.test/
    settings:
      - name: disablesort
        type: checkbox
        default: false
      - name: link
        type: select
        default: "magnet:"
    caps:
      categorymappings:
        - {id: 40, cat: Other}
        - {id: 41, cat: TV}
    download:
      selectors:
        - selector: ul li a[href*="{{ .Config.link }}"]
          attribute: href
    search:
      paths:
        - path: "{{ if and (.Keywords) (eq .Config.disablesort .False) }}sort-{{ else }}{{ end }}search/{{ .Keywords }}/1/"
        - path: "{{ if and (.Keywords) (eq .Config.disablesort .False) }}sort-{{ else }}{{ end }}search/{{ .Keywords }}/2/"
      rows:
        selector: "tr:has(a[href^=\"/torrent/\"]){{ if .Config.uploader }}:x{{ else }}{{ end }}"
      fields:
        title_default:
          selector: td.name a[href^="/torrent/"]
        title_optional:
          optional: true
          selector: td.name a[href^="/torrent/"]:contains(...)
          attribute: href
          filters:
            - name: split
              args: ["/", 3]
        title:
          text: "{{ if .Result.title_optional }}{{ .Result.title_optional }}{{ else }}{{ .Result.title_default }}{{ end }}"
        category_optional:
          optional: true
          selector: td.name a[href^="/sub/"]
          attribute: href
          filters:
            - name: split
              args: ["/", 2]
        category:
          text: "{{ if .Result.category_optional }}{{ .Result.category_optional }}{{ else }}40{{ end }}"
        details:
          selector: td.name a[href^="/torrent/"]
          attribute: href
        download:
          selector: td.name a[href^="/torrent/"]
          attribute: href
        seeders:
          selector: td.seeds
    """;

    static string Page(int n) => n switch
    {
        1 => """
             <table><tbody>
             <tr><td class="name"><a href="/sub/41/0/">tv</a><a href="/torrent/1/Serie.Exemple.S01.1080p.WEB-X/">Serie Exemple S01...</a></td><td class="seeds">50</td></tr>
             <tr><td class="name"><a href="/torrent/2/Autre/">Autre chose</a></td><td class="seeds">3</td></tr>
             </tbody></table>
             """,
        2 => """
             <table><tbody>
             <tr><td class="name"><a href="/sub/41/0/">tv</a><a href="/torrent/3/x/">Serie Exemple S02 1080p WEB-X</a></td><td class="seeds">9</td></tr>
             </tbody></table>
             """,
        _ => """<ul><li><a href="https://cache.test/x.torrent">Torrent</a></li><li><a href="magnet:?xt=urn:btih:abc">Magnet</a></li></ul>""",
    };

    [Fact]
    public async Task MultiplePagesAndTemplatedSelectors()
    {
        var h = new RecordingHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var n = path.StartsWith("/torrent/") ? 3 : path.EndsWith("/2/") ? 2 : 1;
            return (HttpStatusCode.OK, "text/html", Page(n));
        });
        var s = new SiteIndexer(new SiteDefinition(PagesYaml), "", handler: h);
        var items = await s.Search("serie");
        Assert.Equal(["/sort-search/serie/1/", "/sort-search/serie/2/"], h.Requests.Select(r => r.RequestUri!.AbsolutePath));
        Assert.Equal(["Serie.Exemple.S01.1080p.WEB-X", "Autre chose", "Serie Exemple S02 1080p WEB-X"], items.Select(i => i.Title));
        Assert.Equal([[5000], [8000], [5000]], items.Select(i => i.Categories));
        var p = Assert.IsType<TorrentPayload.MagnetLink>(await s.FetchTorrent(items[0]));
        Assert.Equal("magnet:?xt=urn:btih:abc", p.Uri);
    }

    const string FlatYaml = """
    id: api-plate
    name: API plate
    links:
      - https://site.api.test/
    settings:
      - name: apiurl
        type: text
        default: api.api.test
    caps:
      categorymappings:
        - {id: 201, cat: Movies}
        - {id: 205, cat: TV}
    search:
      paths:
        - path: "https://{{ .Config.apiurl }}/{{ if .Keywords }}q.php?q={{ .Keywords }}&cat={{ join .Categories \",\" }}{{ else }}top100.json{{ end }}"
          response:
            type: json
      rows:
        selector: "${{ if .Config.uploader }}:has(username){{ else }}{{ end }}"
      fields:
        _id:
          selector: id
        category:
          selector: category
        title:
          selector: name
          filters:
            - name: re_replace
              args: ["(?i)\\bSeason[\\s\\.]+(\\d{1,2})\\b", "S$1"]
        details:
          text: "{{ .Config.sitelink }}description.php?id={{ .Result._id }}"
        infohash:
          selector: info_hash
        date:
          selector: added
        size:
          selector: size
        seeders:
          selector: seeders
        leechers:
          selector: leechers
    """;

    const string NestedYaml = """
    id: api-imbriquee
    name: API imbriquée
    links:
      - https://films.api.test/
    caps:
      categorymappings:
        - {id: 44, cat: Movies/HD}
        - {id: 45, cat: Movies/SD}
    search:
      paths:
        - path: "api/v2/list.json"
          response:
            type: json
      inputs:
        query_term: "{{ .Keywords }}"
        limit: 50
      rows:
        selector: data.movies
        attribute: torrents
        multiple: true
      fields:
        _quality:
          selector: quality
        category:
          selector: quality
          case:
            "1080p": 44
            "*": 45
        title:
          selector: ..title_long
          optional: true
          default: "{{ .Result._quality }}"
          filters:
            - name: append
              args: " {{ .Result._quality }} -GRP"
        details:
          selector: ..url
        download:
          selector: url
        infohash:
          selector: hash
        date:
          selector: date_uploaded_unix
        size:
          selector: size_bytes
        seeders:
          selector: seeds
    """;

    static RecordingHandler Api() => new((req, _) =>
    {
        var u = req.RequestUri!;
        string body;
        if (u.Host == "films.api.test")
            body = """{"status":"ok","data":{"movie_count":1,"movies":[{"title":"Film Exemple","title_long":"Film Exemple (2024)","url":"https://films.api.test/film/1","torrents":[{"url":"https://films.api.test/torrent/a.torrent","hash":"BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB","quality":"1080p","seeds":40,"size_bytes":2000000000,"date_uploaded_unix":1700000000},{"url":"https://films.api.test/torrent/b.torrent","hash":"CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC","quality":"720p","seeds":10,"size_bytes":900000000,"date_uploaded_unix":1700000000}]}]}}""";
        else if (u.Query.Contains("q=rien"))
            body = """[{"id":"0","name":"No results returned","info_hash":"0000000000000000000000000000000000000000","leechers":"0","seeders":"0","size":"0","added":"0","category":"0"}]""";
        else
            body = """[{"id":"11","name":"Serie Exemple Season 2 1080p WEB-X","info_hash":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","leechers":"5","seeders":"120","size":"2000000000","added":"1700000000","category":"205"},{"id":"12","name":"Film Exemple 2024 1080p","info_hash":"DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD","leechers":"1","seeders":"9","size":"1000","added":"1700000000","category":"201"}]""";
        return (HttpStatusCode.OK, "application/json", body);
    });

    [Fact]
    public async Task FlatApiWithMagnetFromHash()
    {
        var h = Api();
        var s = new SiteIndexer(new SiteDefinition(FlatYaml), "", handler: h);
        var items = await s.Search("serie");
        Assert.Equal("https://api.api.test/q.php?q=serie&cat=", Assert.Single(h.Requests).RequestUri!.ToString());
        Assert.Equal(2, items.Count);
        Assert.Equal("Serie Exemple S2 1080p WEB-X", items[0].Title);
        Assert.Equal([5000], items[0].Categories);
        Assert.Equal(2_000_000_000, items[0].Size);
        Assert.Equal(120, items[0].Seeders);
        Assert.Equal("https://site.api.test/description.php?id=11", items[0].DetailsUrl);
        Assert.Equal(new string('a', 40), items[0].InfoHash);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), items[0].Published);
        Assert.StartsWith("magnet:?xt=urn:btih:aaaaaaaaaa", items[0].Magnet);
        Assert.IsType<TorrentPayload.MagnetLink>(await s.FetchTorrent(items[0]));
        // la ligne factice « aucun résultat » est ignorée
        Assert.Empty(await s.Search("rien"));
    }

    [Fact]
    public async Task NestedRowsReadParentFields()
    {
        var h = Api();
        var s = new SiteIndexer(new SiteDefinition(NestedYaml), "", handler: h);
        var items = await s.Search("film", [2000]);
        Assert.Equal("https://films.api.test/api/v2/list.json?limit=50&query_term=film", h.Requests[0].RequestUri!.ToString());
        Assert.Equal(["Film Exemple (2024) 1080p -GRP", "Film Exemple (2024) 720p -GRP"], items.Select(i => i.Title));
        Assert.Equal([[2040], [2030]], items.Select(i => i.Categories));
        Assert.Equal("https://films.api.test/film/1", items[0].DetailsUrl);
        Assert.Equal("https://films.api.test/torrent/a.torrent", items[0].Link);
        Assert.Equal(new string('b', 40), items[0].InfoHash);
    }

    [Fact]
    public void CatalogHeaderReadsTopLevelKeysOnly()
    {
        const string y = """
        ---
        id: exemple-site
        name: Exemple
        description: "Un site \"public\" de films" # commentaire
        type: public
        language: fr-FR
        links:
          - https://exemple.test/
        settings:
          - name: type
            type: text
        """;
        Assert.Equal(new SiteCatalog.Entry("exemple-site", "Exemple", "Un site \"public\" de films", "fr-FR", "public"), SiteCatalog.Header("fichier", y));
        Assert.Null(SiteCatalog.Header("x", "links:\n  - a"));
    }

    [Fact]
    public void CatalogSortAndFilter()
    {
        List<SiteCatalog.Entry> l = [new("b", "Bravo", "Séries", "en-US", "public"), new("z", "Zoulou", "Films", "fr-FR", "public"), new("a", "alpha", "Animés", "en-US", "public")];
        Assert.Equal(["z", "a", "b"], SiteCatalog.Sort(l, "fr").Select(e => e.Id));
        Assert.Equal(["b"], SiteCatalog.Filter(l, "series").Select(e => e.Id));
        Assert.Equal(["z"], SiteCatalog.Filter(l, "FR-fr").Select(e => e.Id));
    }

    /// Source qui ne connaît un film que sous un titre (site qui nomme ses releases en français).
    sealed class TitleOnlySource(string knownTitle) : IIndexerSource
    {
        public List<int> MovieCategories { get; } = [2000];
        public List<int> TvCategories { get; } = [5000];
        public Task<List<TorznabItem>> Search(string query, IEnumerable<int>? categories = null, int limit = 100, int offset = 0) => Task.FromResult(new List<TorznabItem>());
        public Task<List<TorznabItem>> SearchMovie(string title, int? year, int? tmdbId, string? imdbId) =>
            Task.FromResult(title == knownTitle ? [new TorznabItem { Title = $"{title} 2023 FRENCH 1080p WEB-X", Guid = title, Size = 1, Categories = [2000] }] : new List<TorznabItem>());
        public Task<List<TorznabItem>> SearchTV(string title, IEnumerable<string>? otherTitles, int? season, int? episode, string? imdbId, int? tvdbId = null) => Task.FromResult(new List<TorznabItem>());
        public Task<TorrentPayload> FetchTorrent(TorznabItem item) => Task.FromResult<TorrentPayload>(new TorrentPayload.MagnetLink("x"));
    }

    [Fact]
    public async Task MovieSearchAlsoTriesTheLocalTitle()
    {
        var pool = new IndexerPool([new("fr", "FR", new TitleOnlySource("Winter Break"))]);
        var r = await pool.SearchMovie("The Holdovers", 2023, 1, null, ["Winter Break"]);
        Assert.Equal(["Winter Break"], r.Select(x => x.Guid));
    }

    [Fact]
    public async Task SlowSourceIsLeftAside()
    {
        var slow = new FakeSlowSource();
        var pool = new IndexerPool([new("a", "Lente", slow)]) { Timeout = TimeSpan.FromMilliseconds(100) };
        await Assert.ThrowsAsync<IndexerPool.SourceTimeout>(() => pool.Search("x", null));
        Assert.StartsWith("Lente : échec (pas de réponse à temps)", Assert.Single(pool.Report));
    }

    sealed class FakeSlowSource : IIndexerSource
    {
        public List<int> MovieCategories { get; } = [2000];
        public List<int> TvCategories { get; } = [5000];
        static async Task<List<TorznabItem>> Never() { await Task.Delay(5000); return []; }
        public Task<List<TorznabItem>> Search(string query, IEnumerable<int>? categories = null, int limit = 100, int offset = 0) => Never();
        public Task<List<TorznabItem>> SearchMovie(string title, int? year, int? tmdbId, string? imdbId) => Never();
        public Task<List<TorznabItem>> SearchTV(string title, IEnumerable<string>? otherTitles, int? season, int? episode, string? imdbId, int? tvdbId = null) => Never();
        public Task<TorrentPayload> FetchTorrent(TorznabItem item) => Task.FromResult<TorrentPayload>(new TorrentPayload.MagnetLink("x"));
    }
}
