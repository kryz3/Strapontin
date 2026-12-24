import XCTest
@testable import StrapontinCore

/// Le cast vers une télé, essayé contre une fausse Samsung sur la boucle locale (rien ne sort du Mac).
final class CastPlannerTests: XCTestCase {
    func media(_ source: CastMedia.Source, container: String, video: String = "h264", audio: String?, hls: Bool = false) -> CastMedia {
        CastMedia(source: source, title: "Essai", format: MediaFormat(container: container, videoCodec: video, audioCodec: audio, isHLS: hls))
    }
    let file = CastMedia.Source.file(URL(fileURLWithPath: "/tmp/film.mkv"))
    let live = CastMedia.Source.live(URL(string: "http://iptv.test/live/1.ts")!, headers: [:])

    func testSamsungPlaysAnMKVWithAC3AsIs() throws {
        let p = try CastPlanner.plan(media(file, container: "matroska", audio: "ac3"), for: .samsung(year: 2020)).get()
        XCTAssertEqual(p.route, .serveFile)
        XCTAssertEqual(p.mime, "video/x-matroska")
        XCTAssertTrue(p.byteSeek)
    }

    func testDTSAndTrueHDAreConvertedToAC3VideoKept() throws {
        for a in ["dts", "truehd"] {
            let p = try CastPlanner.plan(media(file, container: "matroska", video: "hevc", audio: a), for: .samsung(year: 2022)).get()
            XCTAssertEqual(p.route, .convert(audio: .toAC3, video: .copy), a)
            XCTAssertEqual(p.mime, "video/mpeg")
            XCTAssertFalse(p.byteSeek)
            XCTAssertTrue(p.seekable, "l'app relance à la position")
        }
    }

    func testAV1OnlyFrom2021() throws {
        let p = try CastPlanner.plan(media(file, container: "matroska", video: "av1", audio: "aac"), for: .samsung(year: 2020)).get()
        XCTAssertEqual(p.route, .convert(audio: .copy, video: .toH264))
        XCTAssertEqual(p.reason, "image AV1 réencodée en H.264")
        XCTAssertEqual(try CastPlanner.plan(media(file, container: "matroska", video: "av1", audio: "aac"), for: .samsung(year: 2023)).get().route,
                       .serveFile)
    }

    func testLiveTSIsRelayedAndHLSConverted() throws {
        let r = try CastPlanner.plan(media(live, container: "mpegts", audio: "aac"), for: .samsung(year: 2020)).get()
        XCTAssertEqual(r.route, .relay)
        XCTAssertFalse(r.seekable)
        let h = try CastPlanner.plan(media(live, container: "hls", audio: "aac", hls: true), for: .samsung(year: 2020)).get()
        XCTAssertEqual(h.route, .convert(audio: .copy, video: .copy))
        XCTAssertEqual(h.reason, "flux HLS recoupé en MPEG-TS")
        XCTAssertFalse(h.seekable)
        // format inconnu (flux pas encore lu) : on relaie
        XCTAssertEqual(try CastPlanner.plan(CastMedia(source: live, title: "Chaîne"), for: .samsung(year: 2020)).get().route, .relay)
    }

    func testAVIWithXviDOnAGenericRendererIsRecut() throws {
        let p = try CastPlanner.plan(media(file, container: "avi", video: "mpeg2video", audio: "mp3"),
                                     for: .generic(mimeTypes: ["video/mpeg"])).get()
        XCTAssertEqual(p.route, .convert(audio: .copy, video: .copy))
    }

    func testSamsungModelYear() {
        XCTAssertEqual(UPnPDescription.samsungYear(model: "QE55Q80TATXXC"), 2020)
        XCTAssertEqual(UPnPDescription.samsungYear(model: "QE65QN90AATXXC"), 2021)
        XCTAssertEqual(UPnPDescription.samsungYear(model: "UE43TU7105KXXC"), 2020)
        XCTAssertEqual(UPnPDescription.samsungYear(model: "UE50AU7105KXXC"), 2021)
        XCTAssertEqual(UPnPDescription.samsungYear(model: "QE55S95DATXXU"), 2024)
        XCTAssertNil(UPnPDescription.samsungYear(model: "Samsung TV"))
    }

    func testClockAndRange() {
        XCTAssertEqual(DIDL.clock(3725.9), "1:02:05")
        XCTAssertEqual(DIDL.seconds("01:02:05.500"), 3725.5)
        XCTAssertNil(DIDL.seconds("NOT_IMPLEMENTED"))
        XCTAssertEqual(CastServer.parseRange("bytes=0-", size: 1000).map { [$0.0, $0.1] }, [0, 999])
        XCTAssertEqual(CastServer.parseRange("bytes=100-199", size: 1000).map { [$0.0, $0.1] }, [100, 199])
        XCTAssertEqual(CastServer.parseRange("bytes=-100", size: 1000).map { [$0.0, $0.1] }, [900, 999])
        XCTAssertNil(CastServer.parseRange("bytes=2000-", size: 1000))
    }

    func testDIDLCarriesSamsungCaptions() {
        let d = DIDL.item(url: URL(string: "http://mac:1/cast/x/film.mkv")!, mime: "video/x-matroska", title: "Film & co",
                          duration: 5400, captions: URL(string: "http://mac:1/cast/y/sous-titres.srt"), artwork: nil, byteSeek: true)
        XCTAssertTrue(d.contains("xmlns:sec=\"http://www.sec.co.kr/\""))
        XCTAssertTrue(d.contains("<sec:CaptionInfoEx sec:type=\"srt\">http://mac:1/cast/y/sous-titres.srt</sec:CaptionInfoEx>"))
        XCTAssertTrue(d.contains("duration=\"1:30:00.000\""))
        XCTAssertTrue(d.contains("Film &amp; co"))
        XCTAssertTrue(d.contains("DLNA.ORG_OP=01"))
    }
}

@MainActor
final class CastSessionTests: XCTestCase {
    var tv: FakeSamsungTV!
    var dir: URL!

    override func setUp() async throws {
        tv = FakeSamsungTV()
        try tv.start()
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("cast-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDown() async throws { tv.stop() }

    func discover() async throws -> CastDevice {
        let found = Box<CastDevice>()
        await SSDPDiscoverer(target: ("127.0.0.1", tv.ssdpPort)).scan(timeout: 1.5) { found.set($0) }
        return try XCTUnwrap(found.value, "la fausse télé n'a pas été trouvée")
    }

    func file(_ name: String, size: Int = 3_000_000) throws -> URL {
        let u = dir.appendingPathComponent(name)
        try Data(repeating: 0x42, count: size).write(to: u)
        return u
    }

    func wait(_ s: CastSession, for what: String, timeout: TimeInterval = 8, _ ok: @escaping (CastSession) -> Bool) async throws {
        let end = Date().addingTimeInterval(timeout)
        while Date() < end {
            if ok(s) { return }
            try await Task.sleep(nanoseconds: 100_000_000)
        }
        XCTFail("attente « \(what) » : phase \(s.phase)")
    }

    func testDiscoveryReadsTheSamsungAndWhatItAccepts() async throws {
        let d = try await discover()
        XCTAssertEqual(d.name, "[TV] Salon")
        XCTAssertTrue(d.isSamsung)
        XCTAssertEqual(d.capabilities.subtitles, .samsungCaptionInfo)
        XCTAssertTrue(d.capabilities.mimeTypes.contains("video/x-matroska"))
        XCTAssertFalse(d.capabilities.audioCodecs.contains("dts"))
        XCTAssertFalse(d.capabilities.acceptsHLS, "modèle 2020 : pas de HLS")
        XCTAssertTrue(d.capabilities.hasVolume)
        XCTAssertEqual(d.host, "127.0.0.1")
    }

    func testAFileIsServedTheSamsungWayAndControlled() async throws {
        let d = try await discover()
        let s = CastSession(pipeline: nil)
        let srt = dir.appendingPathComponent("film.srt")
        try "1\n00:00:01,000 --> 00:00:02,000\nBonjour\n".write(to: srt, atomically: true, encoding: .utf8)
        var m = CastMedia(source: .file(try file("film.mkv")), title: "Film",
                          format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: "ac3", duration: 20))
        m.subtitleFile = srt
        await s.start(m, on: d)
        try await wait(s, for: "lecture") { $0.phase == .playing }
        XCTAssertTrue(s.fetched)
        XCTAssertEqual(s.plan?.route, .serveFile)
        // ce que la télé a reçu : HEAD avec en-têtes DLNA et sous-titres Samsung, puis GET par plage
        let head = try XCTUnwrap(tv.fetches.first { $0.method == "HEAD" })
        XCTAssertEqual(head.headers["transfermode.dlna.org"], "Streaming")
        XCTAssertTrue(head.headers["contentfeatures.dlna.org"]?.hasPrefix("DLNA.ORG_OP=01") == true)
        XCTAssertTrue(head.headers["captioninfo.sec"]?.hasSuffix("sous-titres.srt") == true)
        XCTAssertEqual(head.headers["accept-ranges"], "bytes")
        let get = try XCTUnwrap(tv.fetches.first { $0.method == "GET" })
        XCTAssertEqual(get.status, 206)
        XCTAssertTrue(tv.currentMeta?.contains("sec:CaptionInfoEx") == true)
        // commandes : avance, pause, volume
        await s.seek(to: 12)
        XCTAssertTrue(tv.actions.contains("Seek"))
        try await wait(s, for: "position 12 s") { $0.position >= 11.5 }
        await s.togglePause()
        try await wait(s, for: "pause") { $0.phase == .paused }
        await s.setVolume(35)
        XCTAssertEqual(tv.volume, 35)
        await s.stop()
        XCTAssertEqual(s.phase, .idle)
        XCTAssertEqual(tv.state, "STOPPED")
    }

    func testRefusedFormatSaysSo() async throws {
        tv.accepted = ["video/mp4"]
        let d = try await discover()
        let s = CastSession(pipeline: nil)
        // la télé n'annonce pas le MKV : on n'impose rien, la télé refuse (714) et on le dit
        var dd = d
        dd.capabilities.containers = ["matroska"]
        await s.start(CastMedia(source: .file(try file("x.mkv")), title: "X",
                                format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: "aac")), on: dd)
        guard case .failed(let e) = s.phase else { return XCTFail("\(s.phase)") }
        XCTAssertEqual(e, .formatRefused("[TV] Salon", detail: "type de fichier refusé"))
        XCTAssertEqual(e.localizedDescription, "[TV] Salon refuse cette vidéo (type de fichier refusé).")
    }

    /// La télé refuse le MKV : l'app le lui recoupe en MPEG-TS toute seule, sans rien demander.
    func testRefusedFileIsRecutAutomatically() async throws {
        tv.accepted = ["video/mpeg"]
        let d = try await discover()
        let s = CastSession(pipeline: StubPipeline())
        await s.start(CastMedia(source: .file(try file("z.mkv")), title: "Z",
                                format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: "ac3", duration: 600)), on: d)
        try await wait(s, for: "lecture") { $0.phase == .playing }
        XCTAssertEqual(s.plan?.route, .convert(audio: .copy, video: .copy))
        XCTAssertEqual(s.plan?.reason, "la télé refuse le matroska : recoupé en MPEG-TS")
        await s.stop()
    }

    /// Une chaîne en direct n'est pas lue avant d'être envoyée (une seule connexion chez le fournisseur).
    func testLiveChannelIsNotProbedFirst() async throws {
        let d = try await discover()
        let pipe = StubPipeline()
        let s = CastSession(pipeline: pipe)
        await s.start(CastMedia(source: .live(URL(string: "http://127.0.0.1:9/live/1.ts")!, headers: [:]), title: "Chaîne"), on: d)
        XCTAssertEqual(pipe.probes, 0)
        XCTAssertEqual(s.plan?.route, .relay)
        await s.stop()
    }

    func testATVThatNeverFetchesIsReported() async throws {
        tv.neverFetch = true
        let d = try await discover()
        let s = CastSession(pipeline: nil)
        s.fetchDeadline = 2
        await s.start(CastMedia(source: .file(try file("y.mkv")), title: "Y",
                                format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: "ac3")), on: d)
        try await wait(s, for: "échec") { if case .failed = $0.phase { return true }; return false }
        XCTAssertEqual(s.phase, .failed(.neverFetched("[TV] Salon")))
    }

    /// Conversion : la télé ne peut pas avancer d'elle-même ; l'app relance le flux à la position voulue.
    func testConvertedStreamSeeksByRestartingAtThePosition() async throws {
        let d = try await discover()
        let pipe = StubPipeline()
        let s = CastSession(pipeline: pipe)
        await s.start(CastMedia(source: .file(try file("dts.mkv")), title: "DTS",
                                format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: "dts", duration: 600)), on: d)
        try await wait(s, for: "lecture") { $0.phase == .playing }
        XCTAssertEqual(s.plan?.route, .convert(audio: .toAC3, video: .copy))
        let get = try XCTUnwrap(tv.fetches.first { $0.method == "GET" })
        XCTAssertEqual(get.status, 200)
        XCTAssertTrue(get.headers["contentfeatures.dlna.org"]?.contains("DLNA.ORG_CI=1") == true)
        await s.seek(to: 300)
        try await wait(s, for: "relance à 300 s") { _ in pipe.starts.contains(300) }
        XCTAssertFalse(tv.actions.contains("Seek"), "pas d'ordre Seek sur un flux converti")
        XCTAssertEqual(tv.actions.filter { $0 == "SetAVTransportURI" }.count, 2)
        try await wait(s, for: "position ≥ 300") { $0.position >= 300 }
        await s.stop()
    }
}

final class Box<T>: @unchecked Sendable {
    private let lock = NSLock()
    private var v: T?
    func set(_ x: T) { lock.lock(); v = x; lock.unlock() }
    var value: T? { lock.lock(); defer { lock.unlock() }; return v }
}

/// Une conversion factice : écrit du MPEG-TS bidon (sans fin si `endless`), et note où elle a démarré
/// et combien tournent à la fois.
final class StubPipeline: MediaPipeline, @unchecked Sendable {
    let endless: Bool
    init(endless: Bool = false) { self.endless = endless }
    private let lock = NSLock()
    private var _starts: [Double] = []
    private var _running = 0
    private var _maxRunning = 0
    private var _probes = 0
    var starts: [Double] { lock.lock(); defer { lock.unlock() }; return _starts }
    var running: Int { lock.lock(); defer { lock.unlock() }; return _running }
    var maxRunning: Int { lock.lock(); defer { lock.unlock() }; return _maxRunning }
    var probes: Int { lock.lock(); defer { lock.unlock() }; return _probes }
    func probe(_ source: CastMedia.Source, audioIndex: Int?) async throws -> MediaFormat {
        lock.lock(); _probes += 1; lock.unlock()
        return MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: "dts")
    }
    func convert(_ source: CastMedia.Source, start: Double, audio: CastPlan.AudioAction, video: CastPlan.VideoAction, audioIndex: Int?, into sink: StreamSink) async throws {
        lock.lock(); _starts.append(start); _running += 1; _maxRunning = max(_maxRunning, _running); lock.unlock()
        defer { lock.lock(); _running -= 1; lock.unlock() }
        var packet = Data(repeating: 0xFF, count: 188 * 64); packet[0] = 0x47
        var n = 0
        while endless || n < 40 {
            try Task.checkCancellation()
            try await sink.write(packet)
            n += 1
            if endless { try await Task.sleep(nanoseconds: 5_000_000) }
        }
    }
}

/// Le cœur appelle les pistes à travers le protocole : la vraie implémentation doit être celle appelée.
final class PipelineDispatchTests: XCTestCase {
    struct Fake: MediaPipeline {
        func probe(_ source: CastMedia.Source, audioIndex: Int?) async throws -> MediaFormat { MediaFormat(container: "mkv", videoCodec: "h264", audioCodec: "aac") }
        func convert(_ source: CastMedia.Source, start: Double, audio: CastPlan.AudioAction, video: CastPlan.VideoAction,
                     audioIndex: Int?, into sink: StreamSink) async throws {}
        func tracks(_ source: CastMedia.Source) async throws -> [MediaTrack] { [MediaTrack(index: 2, kind: .subtitle, codec: "subrip", language: "fre", title: nil, isDefault: false)] }
        func subtitleSRT(_ source: CastMedia.Source, index: Int) async throws -> Data { Data("1\n".utf8) }
    }
    func testTracksGoThroughTheRealImplementation() async throws {
        let p: MediaPipeline = Fake()
        let t = try await p.tracks(.file(URL(fileURLWithPath: "/x.mkv")))
        XCTAssertEqual(t.map(\.index), [2])
    }
}
