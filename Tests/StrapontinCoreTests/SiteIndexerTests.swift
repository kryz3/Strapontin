import XCTest
@testable import StrapontinCore

/// Définition et pages inventées, sur le modèle d'une définition publique au format Cardigann (aucun vrai site).
final class SiteIndexerTests: XCTestCase {
    static let yaml = #"""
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
    """#

    static let results = """
    <html><body><table class="table"><thead><tr><th>Cat</th><th>Nom</th></tr></thead><tbody>
    <tr><td title="Films"><i></i></td><td><a href="/detail/123-film">Film Exemple 2024 MULTi 1080p WEBRIP x264-GRP <span>NEW</span></a></td>
        <td>1.4 GB</td><td>152</td><td>12</td><td>40</td><td>3 jours</td></tr>
    <tr><td title="Séries"></td><td><a href="/detail/456-serie">Serie.Exemple.S01E02.VOSTFR.720p.WEB-X</a></td>
        <td>700 MB</td><td>8</td><td>1</td><td>2</td><td>1 jours</td></tr>
    <tr><td title="Ebooks"></td><td><a href="/detail/789-livre">Livre Exemple EPUB</a></td>
        <td>2 MB</td><td>3</td><td>0</td><td>1</td><td>5 jours</td></tr>
    <tr><td colspan="7">publicité</td></tr>
    </tbody></table></body></html>
    """

    static let detail = """
    <html><body><h1>Film Exemple</h1><a class="btn" href="magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Film">Magnet</a></body></html>
    """

    func indexer() throws -> SiteIndexer {
        SiteIndexer(definition: try SiteDefinition(yaml: Self.yaml), address: "", protocolClasses: [StubSite.self])
    }

    func testParsesDefinition() throws {
        let d = try SiteDefinition(yaml: Self.yaml)
        XCTAssertEqual(d.id, "site-exemple")
        XCTAssertEqual(d.links, ["https://site.test/"])
        XCTAssertEqual(d.categoryMap["Films"], 2000)
        XCTAssertEqual(d.categoryMap["Animes"], 5070)
        XCTAssertEqual(d.fields.map(\.name).prefix(4), ["category", "title_phase1", "title_vostfr", "title"])
        XCTAssertEqual(d.settings["vostfr"], "false")
        XCTAssertFalse(d.requiresLogin)
    }

    func testTemplates() {
        let t = "{{ if .Keywords }}recherche/{{ .Keywords }}{{ else }}derniers{{ end }}"
        XCTAssertEqual(SiteTemplate.render(t, ["Keywords": "dune"]), "recherche/dune")
        XCTAssertEqual(SiteTemplate.render(t, ["Keywords": ""]), "derniers")
        XCTAssertEqual(SiteTemplate.render("{{ if .Config.x }}a{{ else }}b{{ end }}", ["Config.x": "false"]), "b")
        XCTAssertEqual(SiteTemplate.render("{{ if and .A .B }}1{{ else if .A }}2{{ else }}3{{ end }}", ["A": "x"]), "2")
        XCTAssertEqual(SiteTemplate.render("q={{ .Query.Keywords }}", ["Query.Keywords": "a b"]), "q=a b")
    }

    func testFilters() {
        XCTAssertEqual(SiteFilters.reReplace("Serie S01", "(?i)(S0)(\\d{1,2})$", "saison $2"), "Serie saison 1")
        XCTAssertEqual(SiteFilters.size("1.4 GB"), Int64(1.4 * 1_073_741_824))
        XCTAssertEqual(SiteFilters.size("700 Mo"), 700 * 1_048_576)
        XCTAssertEqual(SiteFilters.int("1 234"), 1234)
        let now = Date(timeIntervalSince1970: 1_000_000)
        XCTAssertEqual(SiteFilters.date("3 days ago", now: now), now.addingTimeInterval(-3 * 86400))
    }

    func testSearchReadsTheResultsTable() async throws {
        StubSite.paths = []
        let items = try await indexer().search("dune", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(StubSite.paths, ["/recherche/dune"])
        XCTAssertEqual(items.count, 3)
        let film = items[0]
        XCTAssertEqual(film.title, "Film Exemple 2024 MULTi 1080p WEBDL x264-GRP")
        XCTAssertEqual(film.categories, [2000])
        XCTAssertEqual(film.detailsURL, "https://site.test/detail/123-film")
        XCTAssertEqual(film.link, "https://site.test/detail/123-film")
        XCTAssertEqual(film.seeders, 152)
        XCTAssertEqual(film.leechers, 12)
        XCTAssertEqual(film.size, Int64(1.4 * 1_073_741_824))
        XCTAssertEqual(film.downloadFactor, 0)
        XCTAssertNotNil(film.published)
    }

    func testCategoriesAndEmptyQuery() async throws {
        StubSite.paths = []
        let movies = try await indexer().search("", categories: [2000], limit: 100, offset: 0)
        XCTAssertEqual(StubSite.paths, ["/derniers"])
        XCTAssertEqual(movies.map(\.categories), [[2000]])
    }

    func testTVSearchUsesSeasonTag() async throws {
        StubSite.paths = []
        let items = try await indexer().searchTV(title: "Serie Exemple", otherTitles: [], season: 1, episode: nil,
                                                 imdbId: nil, tvdbId: nil)
        // « S01 » final devient « saison 1 » (filtre de la définition), espaces encodés dans le chemin
        XCTAssertEqual(StubSite.paths.first, "/recherche/Serie%20Exemple%20saison%201")
        XCTAssertEqual(items.map(\.categories), [[5000]])
    }

    func testMagnetFromDetailPage() async throws {
        let s = try indexer()
        let film = try await s.search("dune", categories: [2000], limit: 1, offset: 0)[0]
        guard case .magnet(let m) = try await s.fetchTorrent(film) else { return XCTFail() }
        XCTAssertTrue(m.hasPrefix("magnet:?xt=urn:btih:0123456789abcdef"))
    }

    func testAntiBotPageIsReported() async throws {
        let s = SiteIndexer(definition: try SiteDefinition(yaml: Self.yaml), address: "https://protege.test",
                            protocolClasses: [StubSite.self])
        do {
            _ = try await s.search("x", categories: [], limit: 10, offset: 0)
            XCTFail("aurait dû échouer")
        } catch {
            guard case .challenge? = error as? SiteIndexerError else { return XCTFail("\(error)") }
        }
    }

    func testLoginSitesAreRefused() async throws {
        let y = Self.yaml.replacingOccurrences(of: "type: public", with: "type: private\nlogin:\n  path: login")
        let s = SiteIndexer(definition: try SiteDefinition(yaml: y), address: "", protocolClasses: [StubSite.self])
        do {
            _ = try await s.search("x", categories: [], limit: 10, offset: 0)
            XCTFail("aurait dû échouer")
        } catch {
            guard case .needsLogin? = error as? SiteIndexerError else { return XCTFail("\(error)") }
        }
    }

    func testRejectsNonDefinitions() {
        XCTAssertThrowsError(try SiteDefinition(yaml: "<html></html>"))
        XCTAssertThrowsError(try SiteDefinition(yaml: "id: x\nname: y"))
    }
}

final class StubSite: URLProtocol {
    nonisolated(unsafe) static var paths: [String] = []

    override class func canInit(with request: URLRequest) -> Bool { request.url?.host?.hasSuffix(".test") == true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        let url = request.url!
        let path = url.path(percentEncoded: true)
        Self.paths.append(path)
        let body: String
        if url.host == "protege.test" {
            body = "<html><head><title>Just a moment...</title></head><body>cf-chl-widget</body></html>"
        } else if path.hasPrefix("/detail/") {
            body = SiteIndexerTests.detail
        } else {
            body = SiteIndexerTests.results
        }
        let code = url.host == "protege.test" ? 403 : 200
        let resp = HTTPURLResponse(url: url, statusCode: code, httpVersion: nil, headerFields: ["Content-Type": "text/html"])!
        client?.urlProtocol(self, didReceive: resp, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }
}
