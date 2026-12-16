using System.Net;
using Strapontin.Core;
using Xunit;

namespace Strapontin.Core.Tests;

/// Source simulée : renvoie des résultats fixes, ou échoue.
sealed class FakeSource(List<TorznabItem>? items = null, bool fails = false, string tag = "") : IIndexerSource
{
    public List<int> MovieCategories { get; } = [2000];
    public List<int> TvCategories { get; } = [5000];
    Task<List<TorznabItem>> Result() => fails ? throw TorznabException.Unreachable("source.exemple") : Task.FromResult(items ?? []);
    public Task<List<TorznabItem>> Search(string query, IEnumerable<int>? categories = null, int limit = 100, int offset = 0) => Result();
    public Task<List<TorznabItem>> SearchMovie(string title, int? year, int? tmdbId, string? imdbId) => Result();
    public Task<List<TorznabItem>> SearchTV(string title, IEnumerable<string>? otherTitles, int? season, int? episode, string? imdbId, int? tvdbId = null) => Result();
    public Task<TorrentPayload> FetchTorrent(TorznabItem item) => Task.FromResult<TorrentPayload>(new TorrentPayload.MagnetLink(tag));
}

public class IndexerPoolTests
{
    static TorznabItem Item(string title, string guid, string? hash = null) => new() { Title = title, Guid = guid, Size = 1, Categories = [2000], InfoHash = hash };

    [Fact]
    public async Task MergesSourcesInPriorityOrderWithoutDuplicates()
    {
        var a = new FakeSource([Item("Film.2024.MULTi.1080p.WEB-A", "a1", "AAA"), Item("Film.2024.FRENCH.720p.WEB-B", "a2")]);
        var b = new FakeSource([Item("Autre.nom.meme.empreinte", "b1", "aaa"), Item("film.2024.french.720p.web-b", "b2"), Item("Film.2024.MULTi.2160p.WEB-C", "b3")]);
        var pool = new IndexerPool([new("a", "A", a), new("b", "B", b)]);
        var r = await pool.Search("film", MediaKind.Movie);
        Assert.Equal(["a1", "a2", "b3"], r.Select(x => x.Guid));
        Assert.Equal(["a", "a", "b"], r.Select(x => x.SourceId));
        Assert.Empty(pool.Failures);
    }

    [Fact]
    public async Task FailingSourceFallsBackToOthers()
    {
        var pool = new IndexerPool([new("a", "Principale", new FakeSource(fails: true)),
                                    new("b", "Secours", new FakeSource([Item("Serie.S01E01.MULTi.1080p.WEB-X", "s1")]))]);
        var r = await pool.SearchTV("Serie", null, 1, 1, null);
        Assert.Equal(["s1"], r.Select(x => x.Guid));
        Assert.Equal(["Principale"], pool.Failures.Select(f => f.Name));
    }

    [Fact]
    public async Task ThrowsOnlyWhenEverySourceFails()
    {
        var pool = new IndexerPool([new("a", "A", new FakeSource(fails: true)), new("b", "B", new FakeSource(fails: true))]);
        await Assert.ThrowsAnyAsync<Exception>(() => pool.Search("", null));
        await Assert.ThrowsAsync<TorznabException>(() => new IndexerPool([]).Search("x", null));
    }

    [Fact]
    public async Task FetchGoesToTheResultsSource()
    {
        var pool = new IndexerPool([new("a", "A", new FakeSource(tag: "A")), new("b", "B", new FakeSource(tag: "B"))]);
        var p = await pool.FetchTorrent(Item("x", "x") with { SourceId = "b" });
        Assert.Equal("B", Assert.IsType<TorrentPayload.MagnetLink>(p).Uri);
    }

    [Fact]
    public void LegacySingleIndexerBecomesFirstSource()
    {
        var list = IndexerConfig.Migrate("https://indexeur.exemple/api", "2000,2040", null, true, true);
        var ix = Assert.Single(list);
        Assert.Equal(IndexerConfig.PrimaryId, ix.Id);
        Assert.Equal("indexeur.exemple", ix.Name);
        Assert.Equal("2000,2040", ix.MovieCategories);
        Assert.True(ix.FromBuild && ix.Enabled);
        Assert.Empty(IndexerConfig.Migrate(null, null, null, false, false));
    }
}

/// Définition et pages inventées, sur le modèle d'une définition publique au format Cardigann (aucun vrai site).
/// Mêmes données que les tests Mac.
public class SiteIndexerTests
{
    internal const string Yaml = """
    ---
    id: site-exemple
    name: Site exemple
    language: fr-FR
    type: public
    links:
      - https://site.test/
    caps:
      categorymappings:
        - {id: Films, cat: Movies, desc: "Movies"}
        - {id: Séries, cat: TV, desc: "TV"}
        - {id: Animes, cat: TV/Anime, desc: "Anime"}
        - {id: Ebooks, cat: Books, desc: "Books"}
    settings:
      - name: vostfr
        type: checkbox
        label: Remplacer VOSTFR
        default: false
    download:
      selectors:
        - selector: a[href^="magnet:?"]
          attribute: href
    search:
      paths:
        - path: "{{ if .Keywords }}recherche/{{ .Keywords }}{{ else }}derniers{{ end }}"
      keywordsfilters:
        - name: re_replace
          args: ["(?i)(S0)(\\d{1,2})$", "saison $2"]
      rows:
        selector: table.table > tbody > tr:has(a[href^="/detail/"])
      fields:
        category:
          selector: td:nth-child(1)
          attribute: title
        title_phase1:
          selector: a[href^="/detail/"]
          remove: span
          filters:
            - name: replace
              args: ["WEBRIP", "WEBDL"]
        title_vostfr:
          text: "{{ .Result.title_phase1 }}"
          filters:
            - name: re_replace
              args: ["(?i)\\b(vostfr)\\b", "ENGLISH"]
        title:
          text: "{{ if .Config.vostfr }}{{ .Result.title_vostfr }}{{ else }}{{ .Result.title_phase1 }}{{ end }}"
        details:
          selector: a[href^="/detail/"]
          attribute: href
        download:
          selector: a[href^="/detail/"]
          attribute: href
        size:
          selector: td:nth-child(3)
        seeders:
          selector: td:nth-child(4)
        leechers:
          selector: td:nth-child(5)
        date:
          selector: td:nth-child(7)
          filters:
            - name: replace
              args: ["jours", "days"]
            - name: append
              args: " ago"
        downloadvolumefactor:
          text: 0
    """;

    internal const string Results = """
    <html><body><table class="table"><thead><tr><th>Cat</th><th>Nom</th></tr></thead><tbody>
    <tr><td title="Films"><i></i></td><td><a href="/detail/123-film">Film Exemple 2024 MULTi 1080p WEBRIP x264-GRP <span>NEW</span></a></td>
        <td>1.4 GB</td><td>152</td><td>12</td><td>40</td><td>3 jours</td></tr>
    <tr><td title="Séries"></td><td><a href="/detail/456-serie">Serie.Exemple.S01E02.VOSTFR.720p.WEB-X</a></td>
        <td>700 MB</td><td>8</td><td>1</td><td>2</td><td>1 jours</td></tr>
    <tr><td title="Ebooks"></td><td><a href="/detail/789-livre">Livre Exemple EPUB</a></td>
        <td>2 MB</td><td>3</td><td>0</td><td>1</td><td>5 jours</td></tr>
    <tr><td colspan="7">publicité</td></tr>
    </tbody></table></body></html>
    """;

    internal const string Detail = """
    <html><body><h1>Film Exemple</h1><a class="btn" href="magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Film">Magnet</a></body></html>
    """;

    static RecordingHandler Site() => new((req, _) =>
    {
        var url = req.RequestUri!;
        if (url.Host == "protege.test") return (HttpStatusCode.Forbidden, "text/html", "<html><head><title>Just a moment...</title></head><body>cf-chl-widget</body></html>");
        return (HttpStatusCode.OK, "text/html", url.AbsolutePath.StartsWith("/detail/") ? Detail : Results);
    });

    static SiteIndexer Indexer(string address = "", RecordingHandler? h = null, string? yaml = null) =>
        new(new SiteDefinition(yaml ?? Yaml), address, handler: h ?? Site());

    [Fact]
    public void ParsesDefinition()
    {
        var d = new SiteDefinition(Yaml);
        Assert.Equal("site-exemple", d.Id);
        Assert.Equal(["https://site.test/"], d.Links);
        Assert.Equal(2000, d.CategoryMap["Films"]);
        Assert.Equal(5070, d.CategoryMap["Animes"]);
        Assert.Equal(["category", "title_phase1", "title_vostfr", "title"], d.Fields.Take(4).Select(f => f.Name));
        Assert.Equal("false", d.Settings["vostfr"]);
        Assert.False(d.RequiresLogin);
    }

    [Fact]
    public void Templates()
    {
        const string t = "{{ if .Keywords }}recherche/{{ .Keywords }}{{ else }}derniers{{ end }}";
        Assert.Equal("recherche/dune", SiteTemplate.Render(t, new Dictionary<string, string> { ["Keywords"] = "dune" }));
        Assert.Equal("derniers", SiteTemplate.Render(t, new Dictionary<string, string> { ["Keywords"] = "" }));
        Assert.Equal("b", SiteTemplate.Render("{{ if .Config.x }}a{{ else }}b{{ end }}", new Dictionary<string, string> { ["Config.x"] = "false" }));
        Assert.Equal("2", SiteTemplate.Render("{{ if and .A .B }}1{{ else if .A }}2{{ else }}3{{ end }}", new Dictionary<string, string> { ["A"] = "x" }));
    }

    [Fact]
    public void Filters()
    {
        Assert.Equal("Serie saison 1", SiteFilters.ReReplace("Serie S01", @"(?i)(S0)(\d{1,2})$", "saison $2"));
        Assert.Equal((long)(1.4 * 1_073_741_824), SiteFilters.Size("1.4 GB"));
        Assert.Equal(700L * 1_048_576, SiteFilters.Size("700 Mo"));
        Assert.Equal(1234, SiteFilters.Int("1 234"));
        var now = DateTimeOffset.FromUnixTimeSeconds(1_000_000);
        Assert.Equal(now.AddDays(-3), SiteFilters.Date("3 days ago", now));
    }

    [Fact]
    public async Task SearchReadsTheResultsTable()
    {
        var h = Site();
        var items = await Indexer(h: h).Search("dune");
        Assert.Equal("/recherche/dune", h.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal(3, items.Count);
        var film = items[0];
        Assert.Equal("Film Exemple 2024 MULTi 1080p WEBDL x264-GRP", film.Title);
        Assert.Equal([2000], film.Categories);
        Assert.Equal("https://site.test/detail/123-film", film.DetailsUrl);
        Assert.Equal("https://site.test/detail/123-film", film.Link);
        Assert.Equal(152, film.Seeders);
        Assert.Equal(12, film.Leechers);
        Assert.Equal((long)(1.4 * 1_073_741_824), film.Size);
        Assert.Equal(0, film.DownloadFactor);
        Assert.NotNull(film.Published);
    }

    [Fact]
    public async Task CategoriesAndEmptyQuery()
    {
        var h = Site();
        var movies = await Indexer(h: h).Search("", [2000]);
        Assert.Equal("/derniers", h.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal([2000], Assert.Single(movies).Categories);
    }

    [Fact]
    public async Task TVSearchUsesSeasonTag()
    {
        var h = Site();
        var items = await Indexer(h: h).SearchTV("Serie Exemple", null, 1, null, null);
        // « S01 » final devient « saison 1 » (filtre de la définition), espaces encodés dans le chemin
        Assert.Equal("/recherche/Serie%20Exemple%20saison%201", h.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal([5000], Assert.Single(items).Categories);
    }

    [Fact]
    public async Task MagnetFromDetailPage()
    {
        var s = Indexer();
        var film = (await s.Search("dune", [2000], 1))[0];
        var p = Assert.IsType<TorrentPayload.MagnetLink>(await s.FetchTorrent(film));
        Assert.StartsWith("magnet:?xt=urn:btih:0123456789abcdef", p.Uri);
    }

    [Fact]
    public async Task AntiBotPageIsReported()
    {
        // l'adresse forcée est protégée : on retombe sur celle de la définition, qui se lit
        var s = Indexer("https://protege.test");
        Assert.NotEmpty(await s.Search("x"));
        Assert.Equal("site.test", s.ActiveAddress);
        // protégée sans autre adresse : voir SiteSourcesTests.CloudflareIsPermanentAndSaidPlainly
    }

    [Fact]
    public async Task LoginSitesAreRefused()
    {
        var y = Yaml.Replace("type: public", "type: private\nlogin:\n  path: login");
        var e = await Assert.ThrowsAsync<SiteIndexerException>(() => Indexer(yaml: y).Search("x"));
        Assert.Equal(SiteIndexerException.Reason.NeedsLogin, e.Why);
    }

    [Fact]
    public void RejectsNonDefinitions()
    {
        Assert.Throws<SiteDefinition.ParseException>(() => new SiteDefinition("<html></html>"));
        Assert.Throws<SiteDefinition.ParseException>(() => new SiteDefinition("id: x\nname: y"));
    }
}
