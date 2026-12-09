import XCTest
@testable import StrapontinCore

/// Suivi rattaché au titre, quelle que soit la source.
final class WatchStateTests: XCTestCase {
    func p(_ pos: Double, at date: Double, watched: Bool = false) -> WatchPoint {
        WatchPoint(position: pos, duration: 3000, date: date, watched: watched)
    }

    func testKeysAreTitlesNotSources() {
        XCTAssertEqual(TitleKey(.tv, 1399, EpisodeKey(2, 5)).id, "tv:1399:2:5")
        XCTAssertEqual(TitleKey(.movie, 603).id, "movie:603")
        XCTAssertEqual(TitleKey(id: "tv:1399:2:5"), TitleKey(.tv, 1399, EpisodeKey(2, 5)))
        XCTAssertEqual(TitleKey(.movie, 603, EpisodeKey(1, 1)).id, "movie:603")
    }

    func testResumeFromTheMostRecentSourceBothWays() {
        let file = p(600, at: 100), stream = p(1500, at: 200)
        XCTAssertEqual(WatchMerge.resume(file, stream), 1500)          // fichier → streaming
        XCTAssertEqual(WatchMerge.resume(p(2000, at: 300), stream), 2000) // streaming → fichier
        XCTAssertEqual(WatchMerge.resume(p(0, at: 400, watched: true), stream), 0)   // vu ailleurs : depuis le début
        XCTAssertEqual(WatchMerge.resume(p(10, at: 1)), 0)                 // à peine commencé
    }

    func testMixedSeasonChainsAcrossSources() {
        // S1 E1–E3 en fichiers, E4 en streaming, E5 fichier ; S2 seulement en streaming
        let files = [EpisodeKey(1, 1): "/a/1", EpisodeKey(1, 2): "/a/2", EpisodeKey(1, 3): "/a/3", EpisodeKey(1, 5): "/a/5"]
        let streams = [EpisodeKey(1, 4): "http://s/4", EpisodeKey(1, 5): "http://s/5", EpisodeKey(2, 1): "http://s/21"]
        let src = CrossSource.sources(files: files, streams: streams)
        let known = (1...6).map { EpisodeKey(1, $0) } + [EpisodeKey(2, 1), EpisodeKey(2, 2)]
        XCTAssertEqual(CrossSource.next(after: EpisodeKey(1, 3), known: known, sources: src)?.1, .stream("http://s/4"))
        XCTAssertEqual(CrossSource.next(after: EpisodeKey(1, 4), known: known, sources: src)?.1, .file("/a/5"))  // le fichier d'abord
        let six = CrossSource.next(after: EpisodeKey(1, 5), known: known, sources: src)
        XCTAssertEqual(six?.0, EpisodeKey(1, 6)); XCTAssertNil(six?.1)                                        // à télécharger
        XCTAssertEqual(CrossSource.next(after: EpisodeKey(1, 6), known: known, sources: src)?.1, .stream("http://s/21"))
        XCTAssertEqual(CrossSource.previous(before: EpisodeKey(2, 1), sources: src)?.0, EpisodeKey(1, 5))
        XCTAssertEqual(CrossSource.previous(before: EpisodeKey(1, 5), sources: src)?.1, .stream("http://s/4"))
        XCTAssertNil(CrossSource.previous(before: EpisodeKey(1, 1), sources: src))
    }

    func testUpNextUsesTheTitleWhateverTheSource() {
        let known = (1...10).map { EpisodeKey(1, $0) } + [EpisodeKey(2, 1)]
        let src = CrossSource.sources(files: [EpisodeKey(1, 10): "/s1e10"], streams: [EpisodeKey(2, 1): "http://s/21"])
        // S1E10 vu en fichier : à suivre, S2E1 (en streaming)
        let a = CrossSource.upNext(watch: [EpisodeKey(1, 10): p(0, at: 10, watched: true)], known: known, sources: src)
        XCTAssertEqual(a?.0, EpisodeKey(2, 1)); XCTAssertEqual(a?.resume, 0)
        // S2E1 commencé en streaming plus récemment : on le reprend à sa position
        let b = CrossSource.upNext(watch: [EpisodeKey(1, 10): p(0, at: 10, watched: true), EpisodeKey(2, 1): p(900, at: 20)],
                                   known: known, sources: src)
        XCTAssertEqual(b?.0, EpisodeKey(2, 1)); XCTAssertEqual(b?.resume, 900)
        XCTAssertNil(CrossSource.upNext(watch: [:], known: known, sources: src))
        // E4 vu en streaming, E5 lancé automatiquement puis fermé après 3 s : à suivre, E5 (pas E6)
        let c = CrossSource.upNext(watch: [EpisodeKey(1, 4): p(0, at: 10, watched: true), EpisodeKey(1, 5): p(3, at: 11)],
                                   known: known, sources: src)
        XCTAssertEqual(c?.0, EpisodeKey(1, 5)); XCTAssertEqual(c?.resume, 0)
    }

    /// Cas réel (HIMYM, 9 déc.) : S7E8 vu en entier en streaming, puis relance de l'app. Rien n'est encore chargé
    /// sur la série (ni épisodes TMDb, ni streaming) : elle ne doit pas disparaître d'« À suivre ».
    func testUpNextBeforeAnythingIsLoaded() {
        var watch: [EpisodeKey: WatchPoint] = [:]
        for e in 1...8 { watch[EpisodeKey(7, e)] = p(0, at: Double(e), watched: true) }
        let guess = CrossSource.upNext(watch: watch, known: [], sources: [:])
        XCTAssertEqual(guess?.0, EpisodeKey(7, 9)); XCTAssertEqual(guess?.resume, 0)
        // une fois les épisodes connus, c'est eux qui décident (fin de saison : la suivante)
        let known = (1...8).map { EpisodeKey(7, $0) } + [EpisodeKey(8, 1)]
        XCTAssertEqual(CrossSource.upNext(watch: watch, known: known, sources: [:])?.0, EpisodeKey(8, 1))
        XCTAssertNil(CrossSource.upNext(watch: watch, known: (1...8).map { EpisodeKey(7, $0) }, sources: [:]))  // fin de série
    }
}

/// Cas relevés par l'audit du modèle : numérotation, spéciaux, homonymes, années.
final class ModelAuditTests: XCTestCase {
    func ep(_ s: Int, _ e: Int) -> VODEpisode { VODEpisode(id: "\(s)-\(e)", season: s, episode: e, title: "", plot: nil, still: nil, duration: nil, url: "u") }

    func testAbsoluteNumberingIsBroughtBackToSeasons() {
        let list = (1...22).map { ep(1, $0) } + (23...44).map { ep(2, $0) }
        let r = XtreamParser.renumberAbsolute(list)
        XCTAssertEqual(r.filter { $0.season == 2 }.map(\.episode), Array(1...22))
        XCTAssertEqual(r.filter { $0.season == 1 }.map(\.episode), Array(1...22))
        // saison incomplète chez le fournisseur : ses numéros restent
        let partial = (1...10).map { ep(1, $0) } + (5...8).map { ep(2, $0) }
        XCTAssertEqual(XtreamParser.renumberAbsolute(partial).filter { $0.season == 2 }.map(\.episode), [5, 6, 7, 8])
    }

    func testSpecialsNeverChainIn() {
        let src = CrossSource.sources(files: [EpisodeKey(0, 1): "/special", EpisodeKey(1, 1): "/s1e1"], streams: [:])
        XCTAssertEqual(CrossSource.next(after: EpisodeKey(1, 1), known: [EpisodeKey(0, 2)], sources: src)?.0, nil)
        XCTAssertNil(CrossSource.previous(before: EpisodeKey(1, 1), sources: src))
    }

    func testHomonymsAndYearsDoNotMix() {
        let l = VODLookup([
            VODRef(id: "us", kind: .series, name: "EN| The Office (2005)", tmdb: 2316),
            VODRef(id: "uk", kind: .series, name: "EN| The Office (2001)", tmdb: 2996),
            VODRef(id: "noid", kind: .series, name: "FR| The Office (2005)"),
            VODRef(id: "film", kind: .movie, name: "The Office (2005)"),
        ])
        XCTAssertEqual(Set(l.find(kind: .series, tmdbId: 2316, titles: ["The Office"], year: 2005).map(\.id)), ["us", "noid"])
        XCTAssertEqual(l.find(kind: .series, tmdbId: 2996, titles: ["The Office"], year: 2001).map(\.id), ["uk"])
        XCTAssertFalse(l.find(kind: .series, tmdbId: 2316, titles: ["The Office"], year: 2005).contains { $0.kind == .movie })
    }

    func testStreamKeysAreTitles() {
        // la clé de suivi d'une lecture en streaming est celle du titre TMDb, pas celle du flux du fournisseur
        XCTAssertEqual(TitleKey(id: "tv:1100:4:20"), TitleKey(.tv, 1100, EpisodeKey(4, 20)))
        XCTAssertNil(TitleKey(id: "xm123"))
    }
}
