import XCTest
@testable import StrapontinCore

/// Sources par API JSON, sur le modèle des définitions publiques (noms et adresses inventés).
final class SiteJSONTests: XCTestCase {
    static let flat = #"""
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
    """#

    static let nested = #"""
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
    """#

    func testFlatAPIWithMagnetFromHash() async throws {
        StubAPI.urls = []
        let s = SiteIndexer(definition: try SiteDefinition(yaml: Self.flat), address: "", protocolClasses: [StubAPI.self])
        let items = try await s.search("serie", categories: [], limit: 100, offset: 0)
        XCTAssertEqual(StubAPI.urls, ["https://api.api.test/q.php?q=serie&cat="])
        XCTAssertEqual(items.count, 2)
        XCTAssertEqual(items[0].title, "Serie Exemple S2 1080p WEB-X")
        XCTAssertEqual(items[0].categories, [5000])
        XCTAssertEqual(items[0].size, 2_000_000_000)
        XCTAssertEqual(items[0].seeders, 120)
        XCTAssertEqual(items[0].detailsURL, "https://site.api.test/description.php?id=11")
        XCTAssertEqual(items[0].infoHash, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
        XCTAssertEqual(items[0].published, Date(timeIntervalSince1970: 1_700_000_000))
        XCTAssertTrue(items[0].magnet?.hasPrefix("magnet:?xt=urn:btih:aaaaaaaaaa") == true)
        guard case .magnet = try await s.fetchTorrent(items[0]) else { return XCTFail() }
        // la ligne factice « aucun résultat » est ignorée
        let none = try await s.search("rien", categories: [], limit: 100, offset: 0)
        XCTAssertTrue(none.isEmpty)
    }

    func testNestedRowsReadParentFields() async throws {
        StubAPI.urls = []
        let s = SiteIndexer(definition: try SiteDefinition(yaml: Self.nested), address: "", protocolClasses: [StubAPI.self])
        let items = try await s.search("film", categories: [2000], limit: 100, offset: 0)
        XCTAssertEqual(StubAPI.urls.first, "https://films.api.test/api/v2/list.json?limit=50&query_term=film")
        XCTAssertEqual(items.map(\.title), ["Film Exemple (2024) 1080p -GRP", "Film Exemple (2024) 720p -GRP"])
        XCTAssertEqual(items.map(\.categories), [[2040], [2030]])
        XCTAssertEqual(items[0].detailsURL, "https://films.api.test/film/1")
        XCTAssertEqual(items[0].link, "https://films.api.test/torrent/a.torrent")
        XCTAssertEqual(items[0].infoHash, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")
    }
}

final class StubAPI: URLProtocol {
    nonisolated(unsafe) static var urls: [String] = []
    override class func canInit(with request: URLRequest) -> Bool { request.url?.host?.hasSuffix("api.test") == true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}
    override func startLoading() {
        let u = request.url!
        Self.urls.append(u.absoluteString)
        let body: String
        if u.host == "films.api.test" {
            body = #"{"status":"ok","data":{"movie_count":1,"movies":[{"title":"Film Exemple","title_long":"Film Exemple (2024)","url":"https://films.api.test/film/1","torrents":[{"url":"https://films.api.test/torrent/a.torrent","hash":"BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB","quality":"1080p","seeds":40,"size_bytes":2000000000,"date_uploaded_unix":1700000000},{"url":"https://films.api.test/torrent/b.torrent","hash":"CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC","quality":"720p","seeds":10,"size_bytes":900000000,"date_uploaded_unix":1700000000}]}]}}"#
        } else if u.query?.contains("q=rien") == true {
            body = #"[{"id":"0","name":"No results returned","info_hash":"0000000000000000000000000000000000000000","leechers":"0","seeders":"0","size":"0","added":"0","category":"0"}]"#
        } else {
            body = #"[{"id":"11","name":"Serie Exemple Season 2 1080p WEB-X","info_hash":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","leechers":"5","seeders":"120","size":"2000000000","added":"1700000000","category":"205"},{"id":"12","name":"Film Exemple 2024 1080p","info_hash":"DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD","leechers":"1","seeders":"9","size":"1000","added":"1700000000","category":"201"}]"#
        }
        let resp = HTTPURLResponse(url: u, statusCode: 200, httpVersion: nil, headerFields: ["Content-Type": "application/json"])!
        client?.urlProtocol(self, didReceive: resp, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }
}
