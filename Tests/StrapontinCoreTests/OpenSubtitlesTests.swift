import XCTest
@testable import StrapontinCore

final class OpenSubtitlesTests: XCTestCase {
    func testParseAndRank() throws {
        let json = """
        {"data":[
         {"attributes":{"language":"en","release":"Show.S04E20.720p","download_count":900,"files":[{"file_id":1,"file_name":"a.srt"}]}},
         {"attributes":{"language":"fr","release":"Show.S04E20.VOSTFR","download_count":50,"ai_translated":true,"files":[{"file_id":2}]}},
         {"attributes":{"language":"fr","release":"Show.S04E20.FRENCH","download_count":10,"files":[{"file_id":3}]}},
         {"attributes":{"language":"fr","files":[]}}
        ]}
        """
        let r = OpenSubtitlesClient.rank(OpenSubtitlesClient.parseSearch(Data(json.utf8)), languages: ["fr", "en"])
        XCTAssertEqual(r.map(\.id), [3, 2, 1])      // français humain, puis traduit par machine, puis anglais
        XCTAssertTrue(r[1].machineTranslated)
    }
}

final class ScrambleTests: XCTestCase {
    /// Même brouillage que scripts/bundle.sh (XOR « strapontin » + base64), aller-retour avec une clé factice.
    func testRoundTrip() {
        let salt = Array("strapontin".utf8)
        let scrambled = Data(Array("cle-factice-123".utf8).enumerated().map { $0.element ^ salt[$0.offset % salt.count] }).base64EncodedString()
        let back = Data(base64Encoded: scrambled).map { d in String(bytes: d.enumerated().map { $0.element ^ salt[$0.offset % salt.count] }, encoding: .utf8) }
        XCTAssertEqual(back, "cle-factice-123")
        XCTAssertFalse(scrambled.contains("factice"))
    }
}

final class SubtitleSyncTests: XCTestCase {
    func testHash() {
        // que des zéros : l'empreinte vaut la taille
        let zero = Data(count: OpenSubtitlesHash.chunk)
        XCTAssertEqual(OpenSubtitlesHash.hash(size: 200_000, head: zero, tail: zero), String(format: "%016llx", UInt64(200_000)))
        // un mot à 1 au début, un mot à 2 à la fin (petit-boutiste)
        var head = zero, tail = zero
        head[0] = 1; tail[8] = 2
        XCTAssertEqual(OpenSubtitlesHash.hash(size: 200_000, head: head, tail: tail), String(format: "%016llx", UInt64(200_003)))
        // débordement ignoré
        let ff = Data(repeating: 0xFF, count: 8) + Data(count: OpenSubtitlesHash.chunk - 8)
        XCTAssertEqual(OpenSubtitlesHash.hash(size: 1, head: ff, tail: zero), "0000000000000000")
    }

    func testHashFile() throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("hash-\(UUID().uuidString).bin")
        defer { try? FileManager.default.removeItem(at: url) }
        var d = Data(count: 300_000)
        d[0] = 5
        d[300_000 - 8] = 7
        try d.write(to: url)
        XCTAssertEqual(OpenSubtitlesHash.hash(fileAt: url), String(format: "%016llx", UInt64(300_012)))
    }

    func testReleaseSimilarity() {
        let video = "Dune.Part.Two.2024.1080p.BluRay.x264-SPARKS.mkv"
        let same = ReleaseSimilarity.score(subtitle: "Dune.Part.Two.2024.1080p.BluRay.x264-SPARKS", video: video)
        let web = ReleaseSimilarity.score(subtitle: "Dune.Part.Two.2024.1080p.WEB-DL.DDP5.1.H.264-FLUX", video: video)
        let extended = ReleaseSimilarity.score(subtitle: "Dune.Part.Two.2024.EXTENDED.1080p.BluRay.x264-OTHER", video: video)
        XCTAssertGreaterThan(same, web)
        XCTAssertGreaterThan(same, extended)
        XCTAssertGreaterThan(web, extended)
        XCTAssertEqual(ReleaseSimilarity.score(subtitle: "Dune", video: ""), 0)
    }

    func testMergeAndRank() {
        let main = [
            SubtitleResult(id: 1, language: "fr", release: "Film.2024.WEB-DL-AAA", downloads: 5000, hearingImpaired: false, machineTranslated: false),
            SubtitleResult(id: 2, language: "fr", release: "Film.2024.BluRay-BBB", downloads: 100, hearingImpaired: false, machineTranslated: false),
        ]
        let hashed = [SubtitleResult(id: 3, language: "fr", release: "Film.2024.HDTV-CCC", downloads: 3, hearingImpaired: false,
                                     machineTranslated: false, hashMatch: true)]
        let r = OpenSubtitlesClient.merge(main, hashed: hashed, languages: ["fr"], videoNames: ["Film.2024.1080p.BluRay.x264-BBB.mkv"])
        XCTAssertEqual(r.map(\.id), [3, 2, 1])   // empreinte, puis même release, puis le plus téléchargé
    }

    func testSRTRoundTripAndRetime() {
        let text = "\u{FEFF}1\r\n00:00:01,500 --> 00:00:03,000\r\nBonjour\r\n\r\n2\r\n00:01:00,000 --> 00:01:02,250\r\nLigne 1\r\nLigne 2\r\n"
        let cues = SRT.parse(SRT.decode(Data(text.utf8))!)
        XCTAssertEqual(cues, [SubtitleCue(start: 1.5, end: 3, text: "Bonjour"), SubtitleCue(start: 60, end: 62.25, text: "Ligne 1\nLigne 2")])
        XCTAssertEqual(SRT.parse(SRT.write(cues)), cues)
        let moved = SRT.retime(cues, offset: -2, ratio: 2)
        XCTAssertEqual(moved.map(\.start), [1, 118])
        XCTAssertEqual(SRT.retime(cues, offset: -10, ratio: 1).count, 1)   // la première passe avant 0 : retirée
        XCTAssertEqual(SRT.decode(Data([0x43, 0x61, 0x66, 0xE9])), "Café")  // Windows-1252
    }

    /// Un faux film : des voix à des moments réguliers-irréguliers ; le sous-titre est fait pour une version à 25 i/s
    /// (tout est 4 % plus court) et décalé de 7 s. L'aligneur doit retrouver les deux.
    func testAlignerFindsOffsetAndFramerate() {
        var cuesVideo: [SubtitleCue] = []
        var t = 5.0, k = 0
        while t < 1500 {
            let len = 1.0 + Double((k * 7) % 5) * 0.6
            cuesVideo.append(SubtitleCue(start: t, end: t + len, text: ""))
            t += len + 1.5 + Double((k * 13) % 7) * 0.9
            k += 1
        }
        // le son : énergie forte pendant les répliques, bruit faible ailleurs
        let frames = Int(1600 * SubtitleAligner.rate)
        var energies = [Float](repeating: 1e-6, count: frames)
        for c in cuesVideo { for i in Int(c.start * 100)..<Int(c.end * 100) { energies[i] = 1e-2 } }
        let speech = SubtitleAligner.speech(segments: [(0, energies)])

        let ratio = 25 / (24000.0 / 1001)
        // sous-titre d'origine : t_vidéo = t_sub × ratio + 7  →  t_sub = (t_vidéo − 7) / ratio
        let cuesSub = cuesVideo.map { SubtitleCue(start: ($0.start - 7) / ratio, end: ($0.end - 7) / ratio, text: "") }
            .filter { $0.start > 0 }
        let r = SubtitleAligner.align(speech: speech, cues: cuesSub)
        XCTAssertNotNil(r)
        XCTAssertEqual(r!.ratio, ratio, accuracy: 1e-9)
        XCTAssertEqual(r!.offset, 7, accuracy: 0.1)
        XCTAssertGreaterThan(r!.score, r!.unchangedScore)

        // extraits seulement (comme en streaming) : même résultat
        let parts = [(200.0, Array(energies[20000..<50000])), (900.0, Array(energies[90000..<120000]))]
        let r2 = SubtitleAligner.align(speech: SubtitleAligner.speech(segments: parts), cues: cuesSub)
        XCTAssertEqual(r2!.ratio, ratio, accuracy: 1e-9)
        XCTAssertEqual(r2!.offset, 7, accuracy: 0.1)
    }

    func testFFTRoundTrip() {
        var re: [Double] = [1, 2, 3, 4, 0, 0, 0, 0], im = [Double](repeating: 0, count: 8)
        FFT.transform(&re, &im, inverse: false)
        XCTAssertEqual(re[0], 10, accuracy: 1e-9)
        FFT.transform(&re, &im, inverse: true)
        XCTAssertEqual(re[3], 4, accuracy: 1e-9)
        XCTAssertEqual(im[2], 0, accuracy: 1e-9)
    }

    func testFramerates() {
        let ntsc = 24000.0 / 1001
        XCTAssertEqual(SubtitleAligner.standardFps(23.976), ntsc)
        XCTAssertEqual(SubtitleAligner.standardFps(50), 25)
        XCTAssertNil(SubtitleAligner.standardFps(0))
        // sous-titre fait pour 23,976, vidéo IPTV en 25 : tout arrive 4 % plus tôt
        XCTAssertEqual(SubtitleAligner.ratio(subtitleFps: 23.976, videoFps: 25)!, ntsc / 25, accuracy: 1e-9)
        XCTAssertEqual(SubtitleAligner.label(ratio: SubtitleAligner.ratio(subtitleFps: 23.976, videoFps: 25)!), "23,976 → 25 i/s")
        XCTAssertEqual(SubtitleAligner.ratio(subtitleFps: 25, videoFps: 50), 1)
        XCTAssertEqual(SubtitleAligner.candidates(subtitleFps: 23.976, videoFps: 25).count, 1)
        XCTAssertEqual(SubtitleAligner.candidates(subtitleFps: nil, videoFps: 25).count, 3)   // 23,976, 24 ou déjà 25
        XCTAssertEqual(SubtitleAligner.candidates(subtitleFps: nil, videoFps: nil).count, SubtitleAligner.ratios.count)
    }

    func testRankPrefersSameFramerate() {
        let list = [
            SubtitleResult(id: 1, language: "fr", release: "Film", downloads: 900, hearingImpaired: false, machineTranslated: false, fps: 23.976),
            SubtitleResult(id: 2, language: "fr", release: "Film", downloads: 10, hearingImpaired: false, machineTranslated: false, fps: 25),
        ]
        XCTAssertEqual(OpenSubtitlesClient.rank(list, languages: ["fr"], videoFps: 25).map(\.id), [2, 1])
        XCTAssertEqual(OpenSubtitlesClient.rank(list, languages: ["fr"]).map(\.id), [1, 2])
        let json = #"{"data":[{"attributes":{"language":"fr","fps":25.0,"files":[{"file_id":9}]}}]}"#
        XCTAssertEqual(OpenSubtitlesClient.parseSearch(Data(json.utf8)).first?.fps, 25)
    }

    /// Cas réel (How I Met Your Mother S06E01 en IPTV) : vidéo de 20:43,87, sous-titre HDTV dont la dernière réplique
    /// finit à 21:02,59. Sans accélérer, impossible ; 23,976 → 25 la met à 20:10.
    func testDurationRulesOutUnchangedSpeed() {
        let cues = [SubtitleCue(start: 0.8, end: 2, text: ""), SubtitleCue(start: 1260, end: 1262.59, text: "")]
        let r = SubtitleAligner.plausible(SubtitleAligner.ratios.map(\.ratio), cues: cues, videoDuration: 1243.87)
        XCTAssertFalse(r.contains(1))
        XCTAssertEqual(r.first!, (24000.0 / 1001) / 25, accuracy: 1e-9)
        XCTAssertEqual(SubtitleAligner.plausible([1], cues: cues, videoDuration: 1243.87), [1])   // rien ne va : on garde
        XCTAssertEqual(SubtitleAligner.maxOffset(videoDuration: 1243.87), 62.1935, accuracy: 1e-3)
        XCTAssertEqual(SubtitleAligner.maxOffset(videoDuration: 7200), 120)
        // un crédit « Sync by » tout à la fin ne compte pas
        let credited = [SubtitleCue(start: 1, end: 2, text: "Hi"), SubtitleCue(start: 1230, end: 1240, text: "Bye"),
                        SubtitleCue(start: 1300, end: 1305, text: "Sync by n17t01 - www.addic7ed.com")]
        XCTAssertTrue(SubtitleAligner.plausible([1], cues: credited, videoDuration: 1243.87).contains(1))
        XCTAssertTrue(SubtitleAligner.plausible(SubtitleAligner.ratios.map(\.ratio), cues: credited, videoDuration: 1243.87).contains(1))
    }

    /// La durée de la vidéo contre celle de TMDb : accélérée à 25 i/s (≈ −4 %), d'origine, ou on ne sait pas.
    func testPaceFromRuntime() {
        // film de 2 h : 1:55:05 accéléré, 2:00:20 d'origine
        XCTAssertEqual(SubtitleAligner.pace(videoDuration: 6905, runtimeMinutes: 120), .accelerated)
        XCTAssertEqual(SubtitleAligner.pace(videoDuration: 7220, runtimeMinutes: 120), .original)
        // épisode de sitcom : TMDb trop approximatif (HIMYM S6 : 23 min annoncées, 21:37 réelles, 20:45 accéléré)
        XCTAssertNil(SubtitleAligner.pace(videoDuration: 1245.04, runtimeMinutes: 23))
        XCTAssertNil(SubtitleAligner.pace(videoDuration: 1297.2, runtimeMinutes: 23))
        XCTAssertNil(SubtitleAligner.pace(videoDuration: 1245.04, runtimeMinutes: 20))
        // durée inconnue, trop courte, ou sans rapport (montage différent)
        XCTAssertNil(SubtitleAligner.pace(videoDuration: 6905, runtimeMinutes: nil))
        XCTAssertNil(SubtitleAligner.pace(videoDuration: 200, runtimeMinutes: 120))
        XCTAssertNil(SubtitleAligner.pace(videoDuration: 3000, runtimeMinutes: 120))
    }

    /// Vraies durées mesurées (ffprobe) sur le catalogue IPTV de pj, How I Met Your Mother :
    /// FR saison 6 = 25 i/s accéléré (20:41–20:45), FR saison 7 = « 24 i/s » à vitesse normale (21:35),
    /// EN = 23,976 (21:33–21:37). Dernières répliques des vrais sous-titres OpenSubtitles en cache.
    func testAutoRatioOnRealEpisodes() {
        let speedup = (24000.0 / 1001) / 25
        func cues(lastEnd: Double) -> [SubtitleCue] {
            [SubtitleCue(start: 1, end: 3, text: "Kids…"), SubtitleCue(start: lastEnd - 2, end: lastEnd, text: "Bye")]
        }
        func auto(_ last: Double, sub: Double? = nil, video: Double?, duration: Double, runtime: Int? = 23, stream: Bool = true) -> Double? {
            SubtitleAligner.autoRatio(cues: cues(lastEnd: last), subtitleFps: sub, videoFps: video, videoDuration: duration,
                                      runtimeMinutes: runtime, stream: stream)
        }
        // S6E13 FR (sous-titre WEB-DL, dernière réplique 20:55) et S6E20 FR (WEB-DL, 21:07) : ils débordent → 23,976 → 25
        XCTAssertEqual(auto(1255.4, video: 24.9992, duration: 1245.04)!, speedup, accuracy: 1e-9)
        XCTAssertEqual(auto(1267.3, video: 24.9992, duration: 1241.84)!, speedup, accuracy: 1e-9)
        // S6 FR, sous-titre qui finit tôt (ne déborde pas), cadence inconnue : d'office en streaming, pas pour un fichier
        XCTAssertEqual(auto(1200, video: 25, duration: 1244.84)!, speedup, accuracy: 1e-9)
        XCTAssertNil(auto(1200, video: 25, duration: 1244.84, stream: false))
        // S6 FR, OpenSubtitles annonce 23,976 : étiré même sans débordement
        XCTAssertEqual(auto(1200, sub: 23.976, video: 25, duration: 1244.84)!, speedup, accuracy: 1e-9)
        // S6 FR, OpenSubtitles annonce 25 à tort mais le sous-titre déborde : 23,976 → 25 quand même
        XCTAssertEqual(auto(1255.4, sub: 25, video: 25, duration: 1245.04)!, speedup, accuracy: 1e-9)
        // S7E1 FR : « 24 i/s » annoncé, même durée que l'EN → rien, même si le sous-titre est donné pour 23,976
        XCTAssertNil(auto(1280, video: 24, duration: 1295.39))
        XCTAssertNil(auto(1280, sub: 23.976, video: 24, duration: 1295.39))
        // version EN à 23,976 : rien
        XCTAssertNil(auto(1267.3, video: 23.976, duration: 1293.61))
        // sous-titre fait pour du 25 (télé européenne) sur une version accélérée : rien
        XCTAssertNil(auto(1200, sub: 25, video: 25, duration: 1244.84))
        // film : durée TMDb sûre, vidéo à 25 i/s aussi longue que l'original → rien malgré le 23,976 annoncé
        XCTAssertNil(auto(7000, sub: 23.976, video: 25, duration: 7220, runtime: 120))
    }

    /// Réponses de /download : téléchargements restants, et quota atteint avec l'heure de reprise.
    func testDownloadQuotaParsing() {
        let ok = #"{"link":"https://dl.example/f.srt","file_name":"f.srt","requests":3,"remaining":2,"message":"","reset_time":"23 hours","reset_time_utc":"2026-12-08T09:05:00.000Z"}"#
        let i = OpenSubtitlesClient.parseDownload(Data(ok.utf8))
        XCTAssertEqual(i.remaining, 2)
        XCTAssertEqual(i.fileName, "f.srt")
        XCTAssertEqual(i.resetAt, ISO8601DateFormatter().date(from: "2026-12-08T09:05:00Z"))
        let quota = #"{"requests":6,"remaining":-1,"message":"You have downloaded your allowed 5 subtitles for 24h","reset_time_utc":"2026-12-08T09:05:00Z"}"#
        let q = OpenSubtitlesClient.parseDownload(Data(quota.utf8))
        XCTAssertNil(q.link)
        XCTAssertEqual(q.remaining, -1)
        XCTAssertNotNil(q.resetAt)
        XCTAssertTrue(OpenSubtitlesClient.Failure.quota(resetAt: q.resetAt).localizedDescription.contains("reprise à"))
        XCTAssertEqual(OpenSubtitlesClient.Failure.quota(resetAt: nil).localizedDescription, "quota OpenSubtitles atteint pour aujourd'hui")
    }

    /// Ce qui est retenu pour une série : un sous-titre externe (en ligne) n'est jamais « aucun ».
    func testRememberedSubtitles() {
        let eng = TrackTraits(id: 3, language: "eng", title: nil, forced: false, external: false, channels: nil)
        let online = TrackTraits(id: 9, language: nil, title: "EN · How.I.Met…", forced: false, external: true, channels: nil)
        let audio = TrackTraits(id: 1, language: "eng", title: nil, forced: false, external: false, channels: 2)
        // sous-titre en ligne affiché : la piste de la vidéo d'avant reste, et pas « désactivés »
        let a = RememberedTracks.remembering(audio: audio, selected: online, subtitleAction: true,
                                             previous: RememberedTracks(audio: nil, subtitle: eng))
        XCTAssertEqual(a.subtitle, eng)
        XCTAssertEqual(a.subtitleOff, false)
        // « Désactivés » choisi à la main
        XCTAssertEqual(RememberedTracks.remembering(audio: audio, selected: nil, subtitleAction: true, previous: nil).subtitleOff, true)
        // changement d'audio pendant qu'aucun sous-titre n'est affiché : le choix de sous-titres d'avant ne bouge pas
        let b = RememberedTracks.remembering(audio: audio, selected: nil, subtitleAction: false, previous: a)
        XCTAssertEqual(b.subtitle, eng)
        XCTAssertNotEqual(b.subtitleOff, true)
        // choix enregistrés avant ce champ (comme How I Met Your Mother) : se relisent sans « désactivés »
        let old = #"{"audio":{"id":1,"channels":2,"external":false,"forced":false}}"#
        let r = try? JSONDecoder().decode(RememberedTracks.self, from: Data(old.utf8))
        XCTAssertNotNil(r)
        XCTAssertNil(r?.subtitleOff)
    }
}
