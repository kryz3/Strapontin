import XCTest
@testable import StrapontinCore

/// Rangées personnalisées de l'Accueil et nouveau tirage de « Pour toi ».
final class HomeRowsTests: XCTestCase {
    func r(_ id: Int, _ kind: MediaKind = .movie) -> TMDbSearchResult {
        TMDbSearchResult(kind: kind, tmdbId: id, title: "T\(id)", year: 2020, posterPath: nil)
    }

    func row(_ id: String, _ ids: ClosedRange<Int>, tier: HomeRows.Row.Tier = .mixed, keepOwned: Bool = false) -> HomeRows.Row {
        HomeRows.Row(id: id, title: id, items: ids.map { r($0) }, tier: tier, keepOwned: keepOwned)
    }

    func testNoDuplicatesAcrossRows() {
        let rows = [row("a", 1...20, tier: .top), row("b", 10...30), row("c", 15...40)]
        let out = HomeRows.assemble(rows, exclude: [], seed: 1)
        let all = out.flatMap(\.items).map(HomeRows.key)
        XCTAssertEqual(all.count, Set(all).count)
        XCTAssertEqual(out.first?.id, "a", "les rangées du haut restent en tête")
    }

    func testExclusionsAndKeepOwned() {
        let exclude: Set<String> = Set((1...5).map { "movie:\($0)" })
        let out = HomeRows.assemble([row("new", 1...8, tier: .top, keepOwned: true), row("b", 1...20)], exclude: exclude, seed: 3)
        XCTAssertEqual(out[0].items.count, 8, "nouveaux épisodes : on garde ce qu'on possède")
        XCTAssertEqual(out.count, 2); XCTAssertFalse(out[1].items.contains { exclude.contains(HomeRows.key($0)) })
    }

    func testTakenTitlesAndShortRowsDropped() {
        let out = HomeRows.assemble([row("a", 1...10), row("b", 11...14)], exclude: [], taken: ["movie:1", "movie:2"], seed: 2)
        XCTAssertEqual(out.map(\.id), ["a"], "moins de 6 titres : la rangée disparaît")
        XCTAssertFalse(out[0].items.contains { $0.id <= 2 })
    }

    func testRowOrderVariesWithSeedButGenreRowsStayLast() {
        let rows = (0..<6).map { row("m\($0)", ($0 * 100 + 1)...($0 * 100 + 20)) } + [row("g", 900...920, tier: .genre)]
        let orders = Set((0..<20).map { s in HomeRows.assemble(rows, exclude: [], seed: UInt64(s)).map(\.id) })
        XCTAssertGreaterThan(orders.count, 3)
        XCTAssertTrue(orders.allSatisfy { $0.last == "g" })
        XCTAssertEqual(HomeRows.assemble(rows, exclude: [], seed: 7).map(\.id), HomeRows.assemble(rows, exclude: [], seed: 7).map(\.id))
    }

    func testShuffleKeepsTopNearTop() {
        var rng = SeededRandom(seed: 9)
        let out = HomeRows.shuffleNear(Array(0..<50), jitter: 5, rng: &rng)
        XCTAssertEqual(out.sorted(), Array(0..<50))
        for (i, v) in out.enumerated() { XCTAssertLessThan(abs(i - v), 6) }
    }

    func testGems() {
        func p(_ id: Int, vote: Double, pop: Double, votes: Int = 1000) -> TMDbPick {
            TMDbPick(tmdbId: id, kind: .movie, title: "", year: nil, overview: "", posterPath: nil, backdropPath: nil,
                     genreIds: [], vote: vote, voteCount: votes, popularity: pop, because: nil)
        }
        let g = HomeRows.gems([p(1, vote: 8.5, pop: 500), p(2, vote: 8.0, pop: 10), p(3, vote: 7.8, pop: 5),
                               p(4, vote: 6.0, pop: 1), p(5, vote: 9.0, pop: 2, votes: 20), p(6, vote: 7.5, pop: 300)])
        XCTAssertEqual(g.map(\.tmdbId), [2, 3], "bien notées, assez votées, la moitié la moins populaire")
    }

    func testFrequentPeople() {
        let a = CastMember(id: 1, name: "A", character: nil, profilePath: nil)
        let b = CastMember(id: 2, name: "B", character: nil, profilePath: nil)
        let c = CastMember(id: 3, name: "C", character: nil, profilePath: nil)
        let extra = (10...20).map { CastMember(id: $0, name: "x", character: nil, profilePath: nil) }
        let people = HomeRows.frequentPeople([([a, b], 2), ([a, c], 1), ([b], 1), (extra + [c], 5)])
        XCTAssertEqual(people.map(\.person.id), [1, 2], "C n'apparaît en tête d'affiche qu'une fois")
    }

    func testFeedDrawPushesRecentToTheEnd() {
        let ids = (1...30).map { "movie:\($0)" }
        let recent: Set<String> = ["movie:1", "movie:2", "movie:3"]
        let a = FeedDraw.order(ids, id: { $0 }, recent: recent, seed: 1)
        XCTAssertEqual(Set(a.suffix(3)), recent)
        XCTAssertFalse(recent.contains(a[0]))
        let draws = Set((0..<10).map { FeedDraw.order(ids, id: { $0 }, recent: [], seed: UInt64($0)).prefix(5).joined() })
        XCTAssertGreaterThan(draws.count, 1, "chaque ouverture : un autre haut de fil")
    }

    func testDiscoverQueryParams() {
        let q = DiscoverQuery(genres: [18, 35], sort: .recent, minRating: nil, maxRuntime: 100, yearFrom: 2010, yearTo: 2019)
        let p = q.params(.movie)
        XCTAssertEqual(p["with_genres"], "18|35")
        XCTAssertEqual(p["sort_by"], "primary_release_date.desc")
        XCTAssertEqual(p["with_runtime.lte"], "100")
        XCTAssertEqual(p["primary_release_date.gte"], "2010-01-01")
        XCTAssertEqual(p["primary_release_date.lte"], "2019-12-31")
        XCTAssertNil(p["vote_average.gte"])
        let tv = DiscoverQuery(genres: [18]).params(.tv)
        XCTAssertEqual(tv["sort_by"], "popularity.desc")
        XCTAssertEqual(tv["vote_average.gte"], "6.5")
        XCTAssertNil(tv["first_air_date.lte"])
    }
}
