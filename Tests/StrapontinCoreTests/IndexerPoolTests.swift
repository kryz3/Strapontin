import XCTest
@testable import StrapontinCore

/// Source simulée : renvoie des résultats fixes, ou échoue.
private struct FakeSource: IndexerSource {
    var items: [TorznabItem] = []
    var fails = false
    var movieCategories: [Int] = [2000]
    var tvCategories: [Int] = [5000]

    func result() throws -> [TorznabItem] {
        if fails { throw TorznabError.unreachable("source.exemple", reason: "pas de réponse à temps") }
        return items
    }
    func search(_ query: String, categories: [Int], limit: Int, offset: Int) async throws -> [TorznabItem] { try result() }
    func searchMovie(title: String, year: Int?, tmdbId: Int?, imdbId: String?) async throws -> [TorznabItem] { try result() }
    func searchTV(title: String, otherTitles: [String], season: Int?, episode: Int?,
                  imdbId: String?, tvdbId: Int?) async throws -> [TorznabItem] { try result() }
    func fetchTorrent(_ item: TorznabItem) async throws -> TorrentPayload { .magnet("magnet:?xt=urn:btih:\(item.guid)") }
}

final class IndexerPoolTests: XCTestCase {
    func item(_ title: String, guid: String, hash: String? = nil) -> TorznabItem {
        var it = TorznabItem(title: title, guid: guid, size: 1, categories: [2000])
        it.infoHash = hash
        return it
    }

    func testMergesSourcesInPriorityOrderWithoutDuplicates() async throws {
        let a = FakeSource(items: [item("Film.2024.MULTi.1080p.WEB-A", guid: "a1", hash: "AAA"),
                                   item("Film.2024.FRENCH.720p.WEB-B", guid: "a2")])
        let b = FakeSource(items: [item("Autre.nom.meme.empreinte", guid: "b1", hash: "aaa"),
                                   item("film.2024.french.720p.web-b", guid: "b2"),
                                   item("Film.2024.MULTi.2160p.WEB-C", guid: "b3")])
        let pool = IndexerPool([.init(id: "a", name: "A", source: a), .init(id: "b", name: "B", source: b)])
        let r = try await pool.search("film", kind: .movie)
        XCTAssertEqual(r.map(\.guid), ["a1", "a2", "b3"])
        XCTAssertEqual(r.map(\.sourceId), ["a", "a", "b"])
        let failures = await pool.failures
        XCTAssertTrue(failures.isEmpty)
    }

    func testFailingSourceFallsBackToOthers() async throws {
        let down = FakeSource(fails: true)
        let backup = FakeSource(items: [item("Serie.S01E01.MULTi.1080p.WEB-X", guid: "s1")])
        let pool = IndexerPool([.init(id: "a", name: "Principale", source: down), .init(id: "b", name: "Secours", source: backup)])
        let r = try await pool.searchTV(title: "Serie", season: 1, episode: 1, imdbId: nil)
        XCTAssertEqual(r.map(\.guid), ["s1"])
        let failures = await pool.failures
        XCTAssertEqual(failures.map(\.name), ["Principale"])
    }

    func testThrowsOnlyWhenEverySourceFails() async {
        let pool = IndexerPool([.init(id: "a", name: "A", source: FakeSource(fails: true)),
                                .init(id: "b", name: "B", source: FakeSource(fails: true))])
        do {
            _ = try await pool.search("", kind: nil)
            XCTFail("aurait dû échouer")
        } catch {
            // chaque source dit pourquoi, une par ligne
            let m = error.localizedDescription
            XCTAssertTrue(m.hasPrefix("Aucune source n'a répondu :"), m)
            XCTAssertTrue(m.contains("• A : L'indexeur source.exemple ne répond pas : pas de réponse à temps."), m)
            XCTAssertTrue(m.contains("• B :"), m)
        }
    }

    func testEmptyPoolAsksForSettings() async {
        do {
            _ = try await IndexerPool([]).search("x", kind: nil)
            XCTFail("aurait dû échouer")
        } catch { guard case .noKey? = error as? TorznabError else { return XCTFail("\(error)") } }
    }

    func testFetchGoesToTheResultsSource() async throws {
        struct Tagged: IndexerSource {
            let tag: String
            var movieCategories: [Int] { [2000] }
            var tvCategories: [Int] { [5000] }
            func search(_ query: String, categories: [Int], limit: Int, offset: Int) async throws -> [TorznabItem] { [] }
            func searchMovie(title: String, year: Int?, tmdbId: Int?, imdbId: String?) async throws -> [TorznabItem] { [] }
            func searchTV(title: String, otherTitles: [String], season: Int?, episode: Int?,
                          imdbId: String?, tvdbId: Int?) async throws -> [TorznabItem] { [] }
            func fetchTorrent(_ item: TorznabItem) async throws -> TorrentPayload { .magnet(tag) }
        }
        let pool = IndexerPool([.init(id: "a", name: "A", source: Tagged(tag: "A")), .init(id: "b", name: "B", source: Tagged(tag: "B"))])
        var it = item("x", guid: "x")
        it.sourceId = "b"
        guard case .magnet(let m) = try await pool.fetchTorrent(it) else { return XCTFail() }
        XCTAssertEqual(m, "B")
    }

    func testLegacySingleIndexerBecomesFirstSource() {
        let list = IndexerConfig.migrate(endpoint: "https://indexeur.exemple/api", movieCategories: "2000,2040",
                                         tvCategories: nil, fromBuild: true, hasKey: true)
        XCTAssertEqual(list.count, 1)
        XCTAssertEqual(list[0].id, IndexerConfig.primaryId)
        XCTAssertEqual(list[0].name, "indexeur.exemple")
        XCTAssertEqual(list[0].movieCategories, "2000,2040")
        XCTAssertTrue(list[0].fromBuild && list[0].enabled)
        XCTAssertTrue(IndexerConfig.migrate(endpoint: nil, movieCategories: nil, tvCategories: nil,
                                            fromBuild: false, hasKey: false).isEmpty)
    }

    func testConfigRoundTrips() throws {
        let list = [IndexerConfig(id: "x", name: "Secours", endpoint: "https://autre.exemple/api", enabled: false)]
        let back = try JSONDecoder().decode([IndexerConfig].self, from: JSONEncoder().encode(list))
        XCTAssertEqual(back, list)
    }
}

/// Source qui ne connaît un film que sous un titre (site qui nomme ses releases en français).
private struct TitleOnlySource: IndexerSource {
    let knownTitle: String
    var movieCategories: [Int] { [2000] }
    var tvCategories: [Int] { [5000] }
    func search(_ query: String, categories: [Int], limit: Int, offset: Int) async throws -> [TorznabItem] { [] }
    func searchMovie(title: String, year: Int?, tmdbId: Int?, imdbId: String?) async throws -> [TorznabItem] {
        title == knownTitle ? [TorznabItem(title: "\(title) 2023 FRENCH 1080p WEB-X", guid: title, size: 1, categories: [2000])] : []
    }
    func searchTV(title: String, otherTitles: [String], season: Int?, episode: Int?, imdbId: String?, tvdbId: Int?) async throws -> [TorznabItem] { [] }
    func fetchTorrent(_ item: TorznabItem) async throws -> TorrentPayload { .magnet("x") }
}

final class IndexerPoolTitleTests: XCTestCase {
    func testMovieSearchAlsoTriesTheLocalTitle() async throws {
        let pool = IndexerPool([.init(id: "fr", name: "FR", source: TitleOnlySource(knownTitle: "Winter Break"))])
        let r = try await pool.searchMovie(title: "The Holdovers", otherTitles: ["Winter Break"], year: 2023, tmdbId: 1, imdbId: nil)
        XCTAssertEqual(r.map(\.guid), ["Winter Break"])
    }
}
