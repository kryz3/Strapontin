import XCTest
@testable import StrapontinCore

/// La lecture légère des listes entières donne exactement ce que donne la lecture complète.
final class XtreamLeanTests: XCTestCase {
    func testLeanMatchesFull() throws {
        let json = #"""
        [{"num":1,"name":"Film A","stream_id":12,"stream_icon":"http://x/a.jpg","container_extension":"mkv","year":"2019","tmdb":"603"},
         {"name":"Film B","stream_id":"13","stream_icon":"","container_extension":"","releaseDate":"2021-05-01","tmdb_id":550},
         {"name":"Sans id"},
         {"name":123,"stream_id":14.0,"rating":"7.5","category_ids":[1,2]}]
        """#
        let d = Data(json.utf8)
        let lean = try XCTUnwrap(XtreamParser.vodRefsLean(d, kind: .movie))
        XCTAssertEqual(lean.map(\.id), ["xm12", "xm13", "xm14"])
        XCTAssertEqual(lean[0].tmdb, 603); XCTAssertEqual(lean[0].year, 2019); XCTAssertEqual(lean[0].ext, "mkv")
        XCTAssertEqual(lean[1].tmdb, 550); XCTAssertEqual(lean[1].year, 2021); XCTAssertNil(lean[1].ext); XCTAssertNil(lean[1].poster)
        let s = try XCTUnwrap(XtreamParser.vodRefsLean(Data(#"[{"name":"Série","series_id":7,"cover":"http://x/c.jpg"}]"#.utf8), kind: .series))
        XCTAssertEqual(s.first?.id, "xs7"); XCTAssertEqual(s.first?.poster, "http://x/c.jpg")
        XCTAssertNil(XtreamParser.vodRefsLean(Data(#"{"user_info":{"auth":0}}"#.utf8), kind: .movie))
    }

    /// Vraie réponse enregistrée (hors dépôt), si présente : temps et titres.
    func testRealListIfPresent() throws {
        guard let path = ProcessInfo.processInfo.environment["STRAPONTIN_VOD_SAMPLE"] else { throw XCTSkip("pas d'échantillon") }
        let d = try Data(contentsOf: URL(fileURLWithPath: path))
        let t0 = Date()
        let lean = try XCTUnwrap(XtreamParser.vodRefsLean(d, kind: .movie))
        let tl = Date().timeIntervalSince(t0)
        let full = XtreamParser.vodRefs(d, kind: .movie)
        print("ESSAI lean \(lean.count) en \(String(format: "%.2f", tl)) s ; complet \(full.count)")
        XCTAssertEqual(lean.map(\.id), full.map(\.id))
    }
}
