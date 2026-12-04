import XCTest
@testable import StrapontinCore

/// « Mes préférences » et choix par titre : téléchargement, streaming, lecteur, titres similaires.
final class PreferencesTests: XCTestCase {
    func item(_ title: String, gb: Double = 2, seeders: Int = 20, tmdbId: Int? = nil) -> TorznabItem {
        var it = TorznabItem(title: title, guid: title, size: Int64(gb * 1_073_741_824), categories: [2000])
        it.seeders = seeders
        it.tmdbId = tmdbId
        return it
    }

    func best(_ items: [TorznabItem], _ p: GrabPreferences) -> String? {
        ReleasePicker.best(items, prefs: p, where: { _ in true })?.0.title
    }

    let films = ["Film.2020.MULTi.1080p.WEB.x264-A", "Film.2020.VOSTFR.1080p.WEB.x264-B", "Film.2020.MULTi.2160p.WEB.x265-C"]

    func testDefaults() {
        let m = MyPreferences()
        XCTAssertEqual(m.language, .vf)
        XCTAssertEqual(m.quality, .fullHD)
        XCTAssertEqual(m.maxMovieGB, 4)
        XCTAssertEqual(m.maxEpisodeGB, 2)
    }

    func testLanguageDrivesDownloads() {
        let items = films.map { item($0) }
        var mine = MyPreferences()
        XCTAssertEqual(best(items, GrabPreferences().applying(mine, nil)), films[0])
        mine.language = .vostfr
        XCTAssertEqual(best(items, GrabPreferences().applying(mine, nil)), films[1])
        // le choix fait pour ce titre passe avant
        XCTAssertEqual(best(items, GrabPreferences().applying(MyPreferences(), TitleChoice(language: .vostfr))), films[1])
    }

    func testQualityAndSizesFromPreferences() {
        let items = films.map { item($0) }
        XCTAssertEqual(best(items, GrabPreferences().applying(MyPreferences(), TitleChoice(quality: .uhdIfAvailable))), films[2])
        // un film de 6 Go dépasse les 4 Go par défaut
        let big = [item("Film.2020.MULTi.1080p.BluRay.x264-D", gb: 6), item("Film.2020.MULTi.720p.WEB.x264-E", gb: 1.5)]
        XCTAssertEqual(best(big, GrabPreferences().applying(MyPreferences(), nil)), "Film.2020.MULTi.720p.WEB.x264-E")
        var noLimit = MyPreferences()
        noLimit.maxMovieGB = 0
        XCTAssertEqual(best(big, GrabPreferences().applying(noLimit, nil)), "Film.2020.MULTi.1080p.BluRay.x264-D")
    }

    func testEpisodeSizeLimit() {
        let eps = [item("Show.S01E01.MULTi.1080p.WEB.x264-A", gb: 3), item("Show.S01E01.MULTi.720p.WEB.x264-B", gb: 1)]
        XCTAssertEqual(best(eps, GrabPreferences().applying(MyPreferences(), nil)), "Show.S01E01.MULTi.720p.WEB.x264-B")
    }

    func testMigrationKeepsSearchLanguage() {
        XCTAssertEqual(LanguagePref.migrated(from: [.vostfr, .multi]), .vostfr)
        XCTAssertEqual(LanguagePref.migrated(from: [.multi, .vff]), .vf)
        XCTAssertEqual(LanguagePref.migrated(from: GrabPreferences().languages), .vf)
    }

    func testPlayerCodes() {
        XCTAssertEqual(LanguagePref.vf.audioCodes.prefix(3), "fre")
        XCTAssertEqual(LanguagePref.vf.subsWithMatchingAudio, "forced", "VF : pas de sous-titres sur l'audio français, sauf forcés")
        XCTAssertTrue(LanguagePref.vostfr.audioCodes.hasPrefix("eng"))
        XCTAssertEqual(LanguagePref.vostfr.subtitleCodes, "fre,fra,fr")
        XCTAssertEqual(LanguagePref.vo.subtitleCodes, "")
    }

    func testStreamOrderLanguageThenQuality() {
        let names = ["FR| Film 4K VOSTFR", "FR| Film FHD MULTI", "FR| Film HD VF", "FR| Film FHD VOSTFR", "FR| Film 4K MULTI"]
        func order(_ l: LanguagePref, _ q: QualityChoice, pinned: String? = nil) -> [String] {
            StreamRank.order(names, name: { $0 }, label: { $0 }, language: l, quality: q, pinned: pinned)
        }
        XCTAssertEqual(order(.vf, .fullHD).first, "FR| Film FHD MULTI", "VF 1080p : pas la 4K VOSTFR")
        XCTAssertEqual(order(.vf, .uhdIfAvailable).first, "FR| Film 4K MULTI")
        XCTAssertEqual(order(.vostfr, .fullHD).prefix(2), ["FR| Film FHD VOSTFR", "FR| Film 4K VOSTFR"])
        XCTAssertEqual(order(.vf, .fullHD, pinned: "FR| Film HD VF").first, "FR| Film HD VF", "la version choisie pour ce titre d'abord")
    }

    func testStreamOrderCountryPrefix() {
        // How I Met Your Mother chez le fournisseur : six versions sans mention de langue, seul le pays les distingue
        let names = ["IT| How I Met Your Mother", "SW| How I Met Your Mother", "FR| How I Met Your Mother",
                     "AR| How I Met Your Mother", "EN| How I Met Your Mother"]
        func order(_ l: LanguagePref) -> [String] {
            StreamRank.order(names, name: { $0 }, label: { $0 }, language: l, quality: .fullHD)
        }
        XCTAssertEqual(order(.vf).first, "FR| How I Met Your Mother")
        XCTAssertEqual(order(.vf)[1], "EN| How I Met Your Mother", "l'anglais avant les autres langues étrangères")
        XCTAssertEqual(order(.vostfr).last, "AR| How I Met Your Mother")
        // les libellés des sources (« Streaming · 🇮🇹 ») ne gardent que le drapeau
        let labels = ["Streaming · 🇮🇹", "Streaming · 🇫🇷"]
        XCTAssertEqual(StreamRank.order(labels, name: { $0 }, label: { $0 }, language: .vf, quality: .fullHD).first, "Streaming · 🇫🇷")
    }

    func testStreamLanguageDetection() {
        XCTAssertEqual(StreamRank.language(of: "FR| Pioneer One VOSTFR"), .vostfr)
        XCTAssertEqual(StreamRank.language(of: "Film (2020) MULTi 1080p"), .multi)
        XCTAssertEqual(StreamRank.language(of: "Film TRUEFRENCH"), .vff)
        XCTAssertNil(StreamRank.language(of: "FR| Sintel"))
        XCTAssertNil(StreamRank.language(of: "Vivre"), "pas de « vf » dans un mot")
    }

    func testAutoGrabUsesTitleLanguage() {
        var m = Media(tmdbId: 1, kind: .movie, title: "Film")
        m.year = 2020
        let f = Follow(media: m)
        let items = films.map { item($0, tmdbId: 1) }
        let general = GrabPreferences().applying(MyPreferences(), nil)
        let d1 = AutoGrab.decide(items: items, follows: [f], owned: [:], ownedMovies: [], history: [], prefs: general)
        XCTAssertEqual(d1.first?.item.title, films[0])
        let d2 = AutoGrab.decide(items: items, follows: [f], owned: [:], ownedMovies: [], history: [], prefs: general,
                                 languages: [f.id: LanguagePref.vostfr.releaseOrder])
        XCTAssertEqual(d2.first?.item.title, films[1], "Ma liste : la langue choisie pour ce titre")
    }

    func testTitleChoiceEmpty() {
        XCTAssertTrue(TitleChoice().isEmpty)
        XCTAssertFalse(TitleChoice(source: .stream).isEmpty)
        let data = try! JSONEncoder().encode(TitleChoice(language: .vostfr, streamVersion: "Full HD · VOSTFR"))
        XCTAssertEqual(try! JSONDecoder().decode(TitleChoice.self, from: data).streamVersion, "Full HD · VOSTFR")
    }

    func testSimilarTitles() {
        func p(_ id: Int, vote: Double = 7, votes: Int = 500, poster: String? = "/p.jpg") -> TMDbPick {
            TMDbPick(tmdbId: id, kind: .movie, title: "T\(id)", year: 2020, overview: "", posterPath: poster, backdropPath: nil,
                     genreIds: [], vote: vote, voteCount: votes, popularity: 1, because: nil)
        }
        let out = SimilarTitles.merge(recommendations: [p(1), p(2), p(3), p(9, poster: nil)],
                                      similar: [p(2), p(4), p(5, vote: 4), p(6, votes: 3), p(7)],
                                      selfKey: "movie:1", refused: ["movie:3"])
        XCTAssertEqual(out.map(\.tmdbId), [2, 4, 7])
    }
}
