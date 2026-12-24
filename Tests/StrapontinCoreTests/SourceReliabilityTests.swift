import XCTest
@testable import StrapontinCore

/// Sources fiables : mises de côté, DNS de secours, passe-Cloudflare, FlareSolverr.
final class SourceReliabilityTests: XCTestCase {
    final class Clock: @unchecked Sendable { var t = Date(timeIntervalSince1970: 1_000_000) }

    func testThreeFailuresSidelineThenRecover() async {
        let clock = Clock()
        let h = SourceHealth(now: { clock.t })
        await h.failed("a", reason: "x")
        await h.failed("a", reason: "x")
        let notYet = await h.sidelinedUntil("a")
        XCTAssertNil(notYet)
        await h.failed("a", reason: "délai")
        let until = await h.sidelinedUntil("a")
        XCTAssertEqual(until, clock.t.addingTimeInterval(15 * 60))
        // à l'échéance, un nouvel échec : deux fois plus longtemps
        clock.t = clock.t.addingTimeInterval(16 * 60)
        let expired = await h.sidelinedUntil("a")
        XCTAssertNil(expired)
        await h.failed("a", reason: "délai")
        let again = await h.sidelinedUntil("a")
        XCTAssertEqual(again, clock.t.addingTimeInterval(30 * 60))
        // elle répond : elle revient, et on le dit
        final class Box: @unchecked Sendable { var events: [SourceHealth.Event] = [] }
        let box = Box()
        await h.observe { box.events.append($0) }
        await h.succeeded("a")
        let back = await h.sidelinedUntil("a")
        XCTAssertNil(back)
        XCTAssertEqual(box.events, [.recovered(id: "a")])
    }

    func testPauseIsCappedAtSixHours() async {
        let clock = Clock()
        let h = SourceHealth(now: { clock.t })
        for _ in 0..<3 { await h.failed("a", reason: "x") }
        for _ in 0..<10 {
            clock.t = clock.t.addingTimeInterval(7 * 3600)
            await h.failed("a", reason: "x")
        }
        let u = await h.sidelinedUntil("a")
        XCTAssertEqual(u, clock.t.addingTimeInterval(6 * 3600))
    }

    private struct Fake: IndexerSource {
        var fails: Bool
        let calls: Counter
        var movieCategories: [Int] = [2000]
        var tvCategories: [Int] = [5000]
        func search(_ query: String, categories: [Int], limit: Int, offset: Int) async throws -> [TorznabItem] {
            calls.n += 1
            if fails { throw TorznabError.unreachable("x.test", reason: "pas de réponse à temps") }
            return [TorznabItem(title: "Dune.2021.1080p", guid: "1", size: 1, categories: [2000])]
        }
        func searchMovie(title: String, year: Int?, tmdbId: Int?, imdbId: String?) async throws -> [TorznabItem] { [] }
        func searchTV(title: String, otherTitles: [String], season: Int?, episode: Int?, imdbId: String?, tvdbId: Int?) async throws -> [TorznabItem] { [] }
        func fetchTorrent(_ item: TorznabItem) async throws -> TorrentPayload { .magnet("") }
    }
    final class Counter: @unchecked Sendable { var n = 0 }

    func testPoolSkipsASidelinedSourceAndSaysUntilWhen() async throws {
        let h = SourceHealth()
        let down = Counter(), up = Counter()
        let pool = IndexerPool([.init(id: "down", name: "En panne", source: Fake(fails: true, calls: down)),
                                .init(id: "up", name: "Marche", source: Fake(fails: false, calls: up))], health: h)
        for _ in 0..<3 { _ = try await pool.search("dune", kind: nil) }
        XCTAssertEqual(down.n, 3)
        _ = try await pool.search("dune", kind: nil)
        XCTAssertEqual(down.n, 3, "mise de côté : plus interrogée")
        XCTAssertEqual(up.n, 4)
        let f = await pool.failures
        XCTAssertEqual(f.first?.name, "En panne")
        XCTAssertTrue(f.first?.message.hasPrefix("mise de côté jusqu'à ") == true, f.first?.message ?? "")
    }

    func testSidelineReasonIsShort() {
        let e = SiteIndexerError.unreachable("mort.test", reason: SecureDNS.deadDomain)
        XCTAssertEqual(IndexerPool.shortReason(e), "mort.test ne répond pas : nom de domaine introuvable")
        XCTAssertEqual(IndexerPool.shortReason(SiteIndexerError.http(503, host: "x.test")), "x.test répond 503 (le site est en panne de son côté)")
    }

    func testFlareSolverrAddressAndDownMessage() async {
        XCTAssertNil(FlareSolverr(address: "  "))
        XCTAssertEqual(FlareSolverr(address: "localhost:8191")?.address.absoluteString, "http://localhost:8191/v1")
        XCTAssertEqual(FlareSolverr(address: "http://nas.local:8191/")?.address.absoluteString, "http://nas.local:8191/v1")
        // personne n'écoute sur ce port : message clair, avec l'adresse
        let f = FlareSolverr(address: "127.0.0.1:9", timeout: 3)!
        do {
            _ = try await f.fetch(URL(string: "https://site.test/")!, form: nil)
            XCTFail("aurait dû échouer")
        } catch {
            XCTAssertTrue(error.localizedDescription.hasPrefix("FlareSolverr (127.0.0.1:9) ne répond pas : "), error.localizedDescription)
        }
    }

    func testChunkedHTTPBodyIsDecoded() throws {
        let raw = Data("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: text/html\r\n\r\n5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n".utf8)
        let (body, resp) = try HTTP1.parse(raw, url: URL(string: "https://site.test/")!)
        XCTAssertEqual(resp.statusCode, 200)
        XCTAssertEqual(String(decoding: body, as: UTF8.self), "hello world")
        XCTAssertEqual(resp.value(forHTTPHeaderField: "Content-Type"), "text/html")
    }

    func testDeadDomainMessageSaysItIsNotABlock() {
        let e = SiteIndexerError.unreachable("mort.test", reason: SecureDNS.deadDomain)
        XCTAssertTrue(e.localizedDescription.contains("même avec le DNS de secours"))
        XCTAssertTrue(SecureDNS.isLookupFailure(URLError(.cannotFindHost)))
        XCTAssertFalse(SecureDNS.isLookupFailure(URLError(.timedOut)))
    }

    /// En vrai, sur le réseau : STRAPONTIN_LIVE=1 swift test --filter SourceReliabilityTests/testLive
    func testLiveSecureDNSReachesARealSiteByIP() async throws {
        try XCTSkipIf(ProcessInfo.processInfo.environment["STRAPONTIN_LIVE"] == nil)
        let (data, resp) = try await SecureDNS.send(URLRequest(url: URL(string: "https://example.com/")!))
        XCTAssertEqual(resp.statusCode, 200)
        XCTAssertTrue(String(decoding: data, as: UTF8.self).contains("Example Domain"))
        XCTAssertEqual(SecureDNS.usedHosts["example.com"], "Cloudflare")
    }
}
