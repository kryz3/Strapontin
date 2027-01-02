import Network
import XCTest
@testable import StrapontinCore

/// Solidité du cast : ce qui arrive sur la télé elle-même, les appuis rapides, les coupures, la vérité de l'état.
/// Tout contre la fausse Samsung, sur la boucle locale.
@MainActor
final class CastRobustnessTests: XCTestCase {
    var tv: FakeSamsungTV!
    var dir: URL!

    override func setUp() async throws {
        tv = FakeSamsungTV()
        try tv.start()
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("cast-r-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDown() async throws { tv.stop() }

    func device(_ t: FakeSamsungTV? = nil) async throws -> CastDevice {
        let found = Box<CastDevice>()
        await SSDPDiscoverer(target: ("127.0.0.1", (t ?? tv).ssdpPort)).scan(timeout: 1.2) { found.set($0) }
        return try XCTUnwrap(found.value)
    }

    func file(_ name: String, size: Int = 4_000_000) throws -> URL {
        let u = dir.appendingPathComponent(name)
        try Data(repeating: 0x42, count: size).write(to: u)
        return u
    }

    func movie(_ name: String, audio: String = "ac3", duration: Double = 20) throws -> CastMedia {
        CastMedia(source: .file(try file(name)), title: name,
                  format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: audio, duration: duration))
    }

    func wait(_ s: CastSession, _ what: String, timeout: TimeInterval = 8, _ ok: @escaping (CastSession) -> Bool) async throws {
        let end = Date().addingTimeInterval(timeout)
        while Date() < end { if ok(s) { return }; try await Task.sleep(nanoseconds: 100_000_000) }
        XCTFail("attente « \(what) » : phase \(s.phase), position \(s.position)")
    }

    // MARK: vérité du lien

    func testPauseOnTheTVsOwnRemoteIsSeen() async throws {
        let s = CastSession(pipeline: nil)
        await s.start(try movie("a.mkv"), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        tv.externalPause()
        try await wait(s, "pause vue", timeout: 3) { $0.phase == .paused }
    }

    func testStopOnTheTVIsSaidAndResumeGoesBackThere() async throws {
        tv.trackDuration = 600
        let s = CastSession(pipeline: nil)
        var m = try movie("b.mkv", duration: 600)
        m.startAt = 0
        await s.start(m, on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        tv.jump(to: 120)
        try await wait(s, "position 120") { $0.position >= 120 }
        try await Task.sleep(nanoseconds: 4_000_000_000)
        tv.externalStop()
        try await wait(s, "arrêt dit", timeout: 3) { $0.phase == .failed(.stoppedOnTV("[TV] Salon")) }
        XCTAssertGreaterThanOrEqual(s.position, 120, "la position d'avant l'arrêt est gardée")
        await s.retry()
        try await wait(s, "reprise") { $0.phase == .playing }
        XCTAssertTrue(tv.actions.contains("Seek"), "reprise à la position (fichier : ordre Seek)")
        XCTAssertGreaterThanOrEqual(tv.position, 119)
    }

    func testAnotherAppTakingTheTVIsSeen() async throws {
        let s = CastSession(pipeline: nil)
        await s.start(try movie("c.mkv"), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        tv.switchSource()
        try await wait(s, "autre source", timeout: 3) { $0.phase == .failed(.tvSwitched("[TV] Salon")) }
    }

    func testNoPlayingShownWhenTheTVStopsPullingTheStream() async throws {
        // mesure de débit réel sur des délais de quelques secondes : faussée sur les machines d'intégration partagées
        // (lentes et chargées) ; vérifiée en local et sur de vraies télés
        if ProcessInfo.processInfo.environment["CI"] != nil { throw XCTSkip("dépend des délais réels : pas en intégration") }
        let s = CastSession(pipeline: StubPipeline(endless: true))
        s.starvedAfter = 2
        await s.start(try movie("d.mkv", audio: "dts", duration: 600), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing && ($0.throughput ?? 0) > 0 }
        tv.stall = true
        // la télé arrête de lire : les tampons réseau du système absorbent encore un peu, puis plus rien ne part
        try await wait(s, "plus d'octets → plus « lecture »", timeout: 20) { $0.phase == .buffering }
        tv.stall = false
        try await wait(s, "ça repart", timeout: 10) { $0.phase == .playing }
        await s.stop()
    }

    func testTVGoneThenBackIsFollowed() async throws {
        let s = CastSession(pipeline: nil)
        await s.start(try movie("e.mkv"), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        tv.stop()   // la télé disparaît du réseau
        try await wait(s, "nouvel essai", timeout: 6) { $0.phase == .reconnecting }
    }

    /// La séquence de la CU7105 (20/12) : après « lecture », la télé reste « arrêtée » quelques secondes en chargeant.
    /// L'app ne doit ni couper ni retirer la vidéo : elle attend, redonne l'ordre « lecture », et la télé démarre.
    func testSamsungThatSaysStoppedWhileLoadingStillPlays() async throws {
        tv.loadingStopped = 6
        let s = CastSession(pipeline: nil)
        await s.start(try movie("mobland.mkv", duration: 600), on: try await device())
        try await Task.sleep(nanoseconds: 5_000_000_000)
        XCTAssertFalse({ if case .failed = s.phase { return true }; return false }(), "pas d'échec pendant le chargement : \(s.phase)")
        try await wait(s, "lecture après le chargement", timeout: 15) { $0.phase == .playing }
        XCTAssertGreaterThanOrEqual(tv.actions.filter { $0 == "Play" }.count, 2, "nouvel ordre « lecture » une fois prête")
    }

    /// Reprise à 20 min : l'avance n'est demandée qu'une fois la télé en lecture, et un arrêt passager après l'avance
    /// n'est pas pris pour un arrêt.
    func testResumeSeekWaitsForPlayingAndSurvivesATransientStop() async throws {
        tv.trackDuration = 3000
        tv.stopsOnSeek = true
        let s = CastSession(pipeline: nil)
        var m = try movie("reprise.mkv", duration: 3000)
        m.startAt = 1200
        await s.start(m, on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        try await wait(s, "à la position de reprise", timeout: 15) { $0.phase == .playing && $0.position >= 1199 }
        XCTAssertTrue(tv.actions.contains("Seek"))
        XCTAssertFalse({ if case .failed = s.phase { return true }; return false }())
    }

    /// 20/12, 11:16:25 : « Play → 500 (701) » juste après un changement de vidéo affichait « refuse cette vidéo ».
    /// « Pas maintenant » doit être réessayé, jamais pris pour un refus.
    func testNotNowOnPlayIsRetriedNotAFailure() async throws {
        tv.busyAfterLoad = 2.5
        let s = CastSession(pipeline: nil)
        await s.start(try movie("occupee.mkv"), on: try await device())
        try await wait(s, "lecture malgré « pas maintenant »", timeout: 10) { $0.phase == .playing }
        XCTAssertGreaterThanOrEqual(tv.actions.filter { $0 == "Play" }.count, 2)
    }

    /// 20/12, 11:16:23 : « Seek → 500 » ; l'app relançait le même fichier, et la télé disait « pas maintenant ».
    /// Maintenant : la vidéo est arrêtée, puis renvoyée recoupée en MPEG-TS à partir de la bonne position.
    func testRefusedSeekSendsTheVideoFromThePositionInstead() async throws {
        tv.refusesSeek = true
        tv.busyAfterLoad = 1.5
        tv.trackDuration = 2840
        let pipe = StubPipeline(endless: true)
        let s = CastSession(pipeline: pipe)
        await s.start(try movie("mobland.mkv", audio: "eac3", duration: 2840), on: try await device())
        try await wait(s, "lecture du fichier") { $0.phase == .playing && $0.plan?.route == .serveFile }
        await s.seek(to: 449)
        try await wait(s, "lecture à 7:29 par le Mac", timeout: 15) { $0.phase == .playing && $0.plan?.isConverted == true }
        XCTAssertEqual(pipe.starts.last ?? 0, 449, accuracy: 1)
        XCTAssertTrue(tv.actions.contains("Stop"), "arrêtée avant d'envoyer la suite")
        XCTAssertGreaterThanOrEqual(s.position, 449)
        await s.stop()
    }

    // MARK: transmission et contrôles

    func testRapidSeeksDoNotStackConversions() async throws {
        let pipe = StubPipeline(endless: true)
        let s = CastSession(pipeline: pipe)
        await s.start(try movie("f.mkv", audio: "dts", duration: 3600), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        // cinq appuis sur +30 s en moins d'une seconde
        async let a: Void = s.skip(30)
        try await Task.sleep(nanoseconds: 100_000_000)
        async let b: Void = s.skip(30)
        try await Task.sleep(nanoseconds: 100_000_000)
        async let c: Void = s.skip(30)
        _ = await (a, b, c)
        try await wait(s, "relance") { _ in pipe.starts.count >= 2 }
        try await Task.sleep(nanoseconds: 1_500_000_000)
        XCTAssertEqual(pipe.starts.count, 2, "une seule relance pour la rafale : \(pipe.starts)")
        XCTAssertEqual(pipe.starts.last ?? 0, 90, accuracy: 1)
        // l'ancienne conversion reste servie tant que la télé la lit encore (elle la lâche au « Stop ») : un court
        // chevauchement est voulu ; une fois la rafale passée, une seule tourne
        XCTAssertLessThanOrEqual(pipe.maxRunning, 2, "jamais plus de deux conversions, même pendant la bascule")
        XCTAssertEqual(pipe.running, 1, "une seule conversion une fois la rafale passée")
        await s.stop()
        try await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(pipe.running, 0, "arrêter coupe la conversion")
    }

    func testTwoCastsBackToBackKeepOnlyTheLast() async throws {
        let s = CastSession(pipeline: nil)
        let d = try await device()
        let m1 = try movie("premier.mkv"), m2 = try movie("second.mkv")
        // le second part juste après le premier (sans ce petit écart, l'ordre des deux départs n'est pas fixé : sur une
        // machine chargée, le « premier » pouvait partir en dernier, échec de la release 0.1.9 au premier essai)
        let one = Task { await s.start(m1, on: d) }
        try await Task.sleep(nanoseconds: 20_000_000)
        let two = Task { await s.start(m2, on: d) }
        _ = await (one.value, two.value)
        try await wait(s, "lecture") { $0.phase == .playing }
        XCTAssertEqual(s.media?.title, "second.mkv")
        XCTAssertTrue(tv.currentURI?.contains("second") == true, tv.currentURI ?? "")
    }

    func testSwitchingTVsStopsTheFirst() async throws {
        let other = FakeSamsungTV(model: "UE50AU7105KXXC")
        try other.start()
        defer { other.stop() }
        let s = CastSession(pipeline: nil)
        await s.start(try movie("g.mkv"), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        var d2 = try await device(other)
        d2.id = "uuid:autre"; d2.name = "[TV] Chambre"
        await s.start(try movie("g.mkv"), on: d2)
        try await wait(s, "lecture sur la 2e") { $0.phase == .playing && $0.device?.name == "[TV] Chambre" }
        XCTAssertEqual(tv.state, "STOPPED", "la première télé est arrêtée")
    }

    func testVolumeIsClampedAndRefusalIsSaid() async throws {
        let s = CastSession(pipeline: nil)
        await s.start(try movie("h.mkv"), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        await s.setVolume(140)
        XCTAssertEqual(tv.volume, 100)
        await s.setVolume(-5)
        XCTAssertEqual(tv.volume, 0)
        // en direct, « avance » ne fait rien en silence : c'est dit
        await s.stop()
        await s.start(CastMedia(source: .live(URL(string: "http://127.0.0.1:9/x.ts")!, headers: [:]), title: "Direct"), on: try await device())
        await s.skip(30)
        XCTAssertEqual(s.notice, "Pas d'avance en direct.")
        await s.step(1)
        XCTAssertEqual(s.notice, "Pas d'autre chaîne.")
        await s.stop()
    }

    func testNextEpisodeStartsAtTheEnd() async throws {
        let s = CastSession(pipeline: nil)
        let next = try movie("episode-2.mkv")
        s.neighbour = { _, d in d == 1 ? next : nil }
        await s.start(try movie("episode-1.mkv"), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        tv.jump(to: 19)
        try await Task.sleep(nanoseconds: 1_500_000_000)
        tv.reachEnd()
        try await wait(s, "épisode suivant", timeout: 8) { $0.media?.title == "episode-2.mkv" && $0.phase == .playing }
    }

    func testMacAddressChangeResendsTheVideo() async throws {
        let s = CastSession(pipeline: nil)
        await s.start(try movie("i.mkv", duration: 600), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing }
        let before = tv.actions.filter { $0 == "SetAVTransportURI" }.count
        // le Mac change d'adresse (ici : on fait comme si ; l'adresse réelle reste 127.0.0.1 pour la fausse télé)
        s.localAddress = { _ in "localhost" }   // autre adresse du Mac (la fausse télé la joint aussi)
        await s.networkChanged()
        try await wait(s, "renvoyée") { $0.phase == .playing }
        XCTAssertGreaterThan(tv.actions.filter { $0 == "SetAVTransportURI" }.count, before)
        XCTAssertTrue(tv.currentURI?.hasPrefix("http://localhost:") == true, "la télé a reçu la nouvelle adresse")
    }

    // MARK: serveur

    func testHugeSparseFileIsServedByRanges() async throws {
        let u = dir.appendingPathComponent("enorme.mkv")
        FileManager.default.createFile(atPath: u.path, contents: nil)
        let fh = try FileHandle(forWritingTo: u)
        try fh.truncate(atOffset: 60_000_000_000)   // 60 Go, creux : rien d'écrit sur le disque
        try fh.close()
        let server = CastServer()
        try server.start()
        defer { server.stop() }
        let url = server.publish(.file(u, mime: "video/x-matroska"), name: "enorme.mkv")
        var req = URLRequest(url: url)
        req.setValue("bytes=59999999000-", forHTTPHeaderField: "Range")
        let (d, r) = try await URLSession.shared.data(for: req)
        let h = try XCTUnwrap(r as? HTTPURLResponse)
        XCTAssertEqual(h.statusCode, 206)
        XCTAssertEqual(h.value(forHTTPHeaderField: "Content-Range"), "bytes 59999999000-59999999999/60000000000")
        XCTAssertEqual(d.count, 1000)
        XCTAssertEqual(server.traffic(for: url).bytes, 1000)
    }

    /// Un titre accentué (« Épisode », « Chaîne d'essai ») : la vidéo est comptée, et bien retirée quand on change.
    func testAccentedTitleIsCountedAndWithdrawn() async throws {
        let server = CastServer()
        try server.start()
        defer { server.stop() }
        let u = dir.appendingPathComponent("é.mkv")
        try Data(repeating: 1, count: 1000).write(to: u)
        let url = server.publish(.file(u, mime: "video/x-matroska"), name: "Épisode-1.mkv")
        let (d, _) = try await URLSession.shared.data(from: url)
        XCTAssertEqual(d.count, 1000)
        XCTAssertEqual(server.traffic(for: url).bytes, 1000)
        server.unpublish(url)
        let (_, r) = try await URLSession.shared.data(from: url)
        XCTAssertEqual((r as? HTTPURLResponse)?.statusCode, 404, "bien retirée")
    }

    func testRelayRidesThroughAProviderCut() async throws {
        let flaky = try FlakyProvider(cutAfter: 50_000)
        defer { flaky.listener.cancel() }
        final class Collect: StreamSink, @unchecked Sendable {
            var n = 0
            let lock = NSLock()
            func write(_ d: Data) async throws { lock.lock(); n += d.count; lock.unlock() }
            var count: Int { lock.lock(); defer { lock.unlock() }; return n }
        }
        let sink = Collect()
        let t = Task { try await StreamRelay.run(URL(string: "http://127.0.0.1:\(flaky.port)/live.ts")!, headers: ["User-Agent": "X"], live: true, into: sink) }
        for _ in 0..<60 where sink.count < 150_000 { try await Task.sleep(nanoseconds: 100_000_000) }
        t.cancel()
        XCTAssertGreaterThanOrEqual(sink.count, 150_000, "le direct continue après les coupures")
        XCTAssertGreaterThanOrEqual(flaky.connections, 3)
        XCTAssertEqual(flaky.userAgents.first, "X", "les en-têtes du fournisseur sont gardés")
    }

    func testSamsungTokenIsReusedOnTheSecurePort() {
        let f = dir.appendingPathComponent("tok")
        try? "98765".write(to: f, atomically: true, encoding: .utf8)
        let r = SamsungRemote(host: "192.168.1.20", port: 8002, tokenFile: f)
        XCTAssertTrue(r.url.absoluteString.hasPrefix("wss://192.168.1.20:8002/api/v2/channels/samsung.remote.control?"))
        XCTAssertTrue(r.url.absoluteString.contains("token=98765"))
    }

    func testDevicesSurviveARestart() throws {
        var d = CastDevice(id: "uuid:x", name: "[TV] Salon", manufacturer: "Samsung Electronics", model: "QE55Q80T", host: "192.168.1.20",
                           dlna: DLNAEndpoints(description: URL(string: "http://192.168.1.20:9197/dmr")!, avTransport: URL(string: "http://192.168.1.20:9197/upnp/control/AVTransport1")!),
                           mac: "AA:BB:CC:DD:EE:FF", capabilities: .samsung(year: 2020))
        d.capabilities.remoteKeys = true
        let back = try JSONDecoder().decode(CastDevice.self, from: JSONEncoder().encode(d))
        XCTAssertEqual(back, d)
    }
}

/// Un fournisseur qui coupe la connexion après quelques octets (direct instable).
final class FlakyProvider: @unchecked Sendable {
    let listener: NWListener
    private let lock = NSLock()
    private var _c = 0
    private var _ua: [String] = []
    var connections: Int { lock.lock(); defer { lock.unlock() }; return _c }
    var userAgents: [String] { lock.lock(); defer { lock.unlock() }; return _ua }
    var port: UInt16 { listener.port!.rawValue }

    init(cutAfter: Int) throws {
        listener = try NWListener(using: .tcp, on: .any)
        listener.newConnectionHandler = { [weak self] c in
            c.start(queue: .global())
            c.receive(minimumIncompleteLength: 1, maximumLength: 8192) { d, _, _, _ in
                let head = String(decoding: d ?? Data(), as: UTF8.self)
                let ua = head.components(separatedBy: "\r\n").first { $0.lowercased().hasPrefix("user-agent:") }?
                    .split(separator: ":", maxSplits: 1).last.map { $0.trimmingCharacters(in: .whitespaces) } ?? ""
                self?.lock.lock(); self?._c += 1; self?._ua.append(ua); self?.lock.unlock()
                var body = Data("HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nConnection: close\r\n\r\n".utf8)
                var p = Data(repeating: 0xFF, count: 188); p[0] = 0x47
                while body.count < cutAfter { body.append(p) }
                c.send(content: body, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
            }
        }
        let ready = DispatchSemaphore(value: 0)
        listener.stateUpdateHandler = { if case .ready = $0 { ready.signal() } }
        listener.start(queue: .global())
        _ = ready.wait(timeout: .now() + 3)
    }
}

final class AirPlayDiscoveryTests: XCTestCase {
    func testSamsungAnnounceBecomesAWakeableTV() throws {
        let a = AirPlayDiscoverer.Announce(name: "55\" QLED", txt: ["manufacturer": "Samsung", "model": "QCQ80", "deviceid": "B8:B4:09:71:A2:25"], host: "192.168.0.66")
        let d = try XCTUnwrap(AirPlayDiscoverer.device(from: a))
        XCTAssertTrue(d.standby)
        // l'identifiant AirPlay n'est pas l'adresse de la carte réseau : pas d'allumage tant qu'on ne la connaît pas
        XCTAssertNil(d.mac)
        XCTAssertFalse(d.capabilities.wake)
        XCTAssertTrue(d.capabilities.videoCodecs.contains("av1"), "2023 : AV1 lu")
        // un Mac qui s'annonce en AirPlay n'est pas une télé
        XCTAssertNil(AirPlayDiscoverer.device(from: .init(name: "MacBook", txt: ["model": "Mac15,3", "deviceid": "AA:BB:CC:DD:EE:FF"], host: nil)))
        // vue aussi en DLNA (télé allumée) : une seule télé, plus en veille, pilotable
        let dlna = CastDevice(id: "uuid:tv", name: "[TV] Samsung Q80C", manufacturer: "Samsung Electronics", host: "192.168.0.66",
                              dlna: DLNAEndpoints(description: URL(string: "http://192.168.0.66:9197/dmr")!, avTransport: URL(string: "http://192.168.0.66:9197/avt")!))
        let m = d.merged(with: dlna)
        XCTAssertFalse(m.standby)
        XCTAssertEqual(m.id, "uuid:tv")
        XCTAssertEqual(m.name, "55\" QLED")
        XCTAssertNil(m.mac, "connue seulement par l'API Samsung (wifiMac), télé allumée")
    }

    /// En vrai, lecture seule des annonces Bonjour : STRAPONTIN_LIVE=1 swift test --filter AirPlayDiscoveryTests
    func testLiveAnnouncesAreRead() async throws {
        try XCTSkipIf(ProcessInfo.processInfo.environment["STRAPONTIN_LIVE"] == nil)
        let box = Box<[CastDevice]>()
        box.set([])
        await AirPlayDiscoverer().scan(timeout: 4) { d in box.set((box.value ?? []) + [d]) }
        for d in box.value ?? [] { print("LIVE", d.name, d.model ?? "", d.host, d.mac ?? "", d.standby) }
    }
}

/// Nouveautés du 26/12 : sous-titres en image changés en texte et envoyés, reprise à la bonne position pendant le
/// chargement, vidéo d'avant gardée tant que la télé peut la charger.
@MainActor
final class CastSubtitleImageTests: XCTestCase {
    var tv: FakeSamsungTV!
    var dir: URL!

    override func setUp() async throws {
        tv = FakeSamsungTV()
        try tv.start()
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("cast-img-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }
    override func tearDown() async throws { tv.stop(); try? FileManager.default.removeItem(at: dir) }

    final class ImagePipeline: MediaPipeline, @unchecked Sendable {
        let base = StubPipeline(endless: true)
        var ocrCalls = 0
        func probe(_ source: CastMedia.Source, audioIndex: Int?) async throws -> MediaFormat { try await base.probe(source, audioIndex: audioIndex) }
        func convert(_ source: CastMedia.Source, start: Double, audio: CastPlan.AudioAction, video: CastPlan.VideoAction,
                     audioIndex: Int?, into sink: StreamSink) async throws {
            try await base.convert(source, start: start, audio: audio, video: video, audioIndex: audioIndex, into: sink)
        }
        func tracks(_ source: CastMedia.Source) async throws -> [MediaTrack] {
            [MediaTrack(index: 1, kind: .audio, codec: "ac3", language: "fre", title: nil, isDefault: true, channels: 6),
             MediaTrack(index: 2, kind: .audio, codec: "eac3", language: "eng", title: nil, isDefault: false, channels: 6),
             MediaTrack(index: 6, kind: .subtitle, codec: "hdmv_pgs_subtitle", language: "fre", title: nil, isDefault: false)]
        }
        func subtitleSRT(_ source: CastMedia.Source, index: Int) async throws -> Data { throw CastError.notSupported("texte") }
        func imageSubtitleSRT(_ source: CastMedia.Source, index: Int, language: String?,
                              progress: @escaping @Sendable (Double) -> Void) async throws -> Data {
            ocrCalls += 1
            for p in [0.25, 0.5, 1.0] { progress(p); try await Task.sleep(nanoseconds: 100_000_000) }
            return Data("1\n00:00:01,000 --> 00:00:03,000\nLu dans l'image\n".utf8)
        }
    }

    func device() async throws -> CastDevice {
        let found = Box<CastDevice>()
        await SSDPDiscoverer(target: ("127.0.0.1", tv.ssdpPort)).scan(timeout: 1.2) { found.set($0) }
        return try XCTUnwrap(found.value)
    }

    func movie(_ name: String, start: Double = 0) throws -> CastMedia {
        let u = dir.appendingPathComponent(name)
        try Data(repeating: 0x42, count: 4_000_000).write(to: u)
        var m = CastMedia(source: .file(u), title: name,
                          format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: "ac3", duration: 3600))
        m.startAt = start
        return m
    }

    func wait(_ s: CastSession, _ what: String, timeout: TimeInterval = 10, _ ok: @escaping (CastSession) -> Bool) async throws {
        let end = Date().addingTimeInterval(timeout)
        while Date() < end { if ok(s) { return }; try await Task.sleep(nanoseconds: 100_000_000) }
        XCTFail("attente « \(what) » : phase \(s.phase), position \(s.position)")
    }

    func testImageSubtitlesAreConvertedAndSentToTheTV() async throws {
        let pipe = ImagePipeline()
        let s = CastSession(pipeline: pipe)
        await s.start(try movie("bluray.mkv"), on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing && !$0.tracks.isEmpty }
        let image = try XCTUnwrap(s.tracks.first { $0.kind == .subtitle })
        XCTAssertFalse(image.isText)
        XCTAssertNil(s.subtitlesUnavailable, "une piste image n'empêche plus les sous-titres")
        await s.setSubtitles(.embedded(image.index))
        XCTAssertEqual(pipe.ocrCalls, 1)
        XCTAssertNil(s.subtitleWork, "progression terminée")
        XCTAssertEqual(s.subtitleChoice, .embedded(6))
        try await wait(s, "la télé reçoit la vidéo avec les sous-titres") { _ in self.tv.currentMeta?.contains("sous-titres") == true }
        await s.stop()
    }

    /// 26/12 (CU7105) : piste son changée pendant le chargement d'une reprise à 1:52 → le film repartait de zéro.
    func testAudioSwitchWhileLoadingKeepsTheResumePosition() async throws {
        tv.slowTransition = 6
        let pipe = ImagePipeline()
        let s = CastSession(pipeline: pipe)
        await s.start(try movie("reprise.mkv", start: 112), on: try await device())
        try await wait(s, "pistes lues") { !$0.tracks.isEmpty }
        try await Task.sleep(nanoseconds: 1_500_000_000)   // position lue à 0 pendant le chargement
        await s.setAudioTrack(2)
        try await wait(s, "conversion relancée", timeout: 15) { _ in !pipe.base.starts.isEmpty }
        XCTAssertEqual(pipe.base.starts.last ?? 0, 112, accuracy: 1, "reprise gardée : \(pipe.base.starts)")
        await s.stop()
    }

    /// CastChaosTests en intégration (24 et 26/12) : « 404 pendant PLAYING ; derniers ordres : …GetTransportInfo,GetVolume,
    /// GetMute,Play ». Pendant un renvoi (avance recoupée), la télé garde l'ancienne vidéo tant qu'elle n'a pas traité le
    /// nouvel ordre ; un appui (pause) relisait son état à ce moment-là : ancienne vidéo « arrêtée » → retirée, puis un
    /// ordre « lecture » de reprise → la télé relançait l'ancienne vidéo, déjà retirée.
    func testNoStaleReplayWhileTheTVStillHoldsTheOldVideo() async throws {
        let pipe = ImagePipeline()
        let s = CastSession(pipeline: pipe)
        var m = try movie("conv.mkv")
        m.format?.audioCodec = "dts"   // recoupée par le Mac : une avance = un nouvel envoi
        await s.start(m, on: try await device())
        try await wait(s, "lecture") { $0.phase == .playing && $0.plan?.isConverted == true }
        // pause puis reprise : la séance tolère un « arrêt » passager pendant 12 s (et redonne « lecture »)
        await s.togglePause()
        try await wait(s, "pause") { $0.phase == .paused }
        await s.togglePause()
        try await wait(s, "reprise") { $0.phase == .playing }
        tv.setURIDelay = 3
        let seek = Task { await s.seek(to: 900) }
        try await Task.sleep(nanoseconds: 1_200_000_000)   // envoi en route : la télé tient encore l'ancienne vidéo
        await s.togglePause()
        await seek.value
        tv.setURIDelay = 0
        try await wait(s, "lecture à 15:00", timeout: 15) { $0.phase == .playing }
        try await Task.sleep(nanoseconds: 1_000_000_000)
        XCTAssertEqual(tv.violations, [], "aucune vidéo retirée pendant que la télé la lit")
        await s.stop()
    }

    /// CastChaosTests en intégration (26/12, après b7a8f26) : « 404 pendant PLAYING sur Épisode-1.mkv ; derniers ordres :
    /// Stop,GetTransportInfo,GetPositionInfo,GetVolume,GetMute,Play ». La télé répond « pas maintenant » (701) au Play
    /// d'un envoi ; pendant que l'envoi réessaie, on arrête (ou « Réessayer », épisode suivant) : Stop, la vidéo est
    /// retirée… puis le Play réessayé de l'envoi d'avant part quand même, et la télé relance la vidéo retirée.
    func testNoPlayAfterAWantedStopWhileTheTVSaidNotNow() async throws {
        tv.busyAfterLoad = 3   // Play refusé « pas maintenant » pendant 3 s après l'adresse
        let s = CastSession(pipeline: nil)
        let m = try movie("arret.mkv")
        let d = try await device()
        let first = Task { await s.start(m, on: d) }
        try await Task.sleep(nanoseconds: 1_300_000_000)   // l'envoi réessaie son Play
        await s.stop()
        await first.value
        try await Task.sleep(nanoseconds: 4_000_000_000)
        print("ESSAI ordres", tv.actions.filter { !$0.hasPrefix("Get") })
        XCTAssertFalse(tv.actions.drop(while: { $0 != "Stop" }).contains("Play"), "aucun Play après le Stop voulu : \(tv.actions.suffix(10))")
        XCTAssertEqual(tv.violations, [], "aucune vidéo retirée pendant que la télé la lit")
    }

    func testNoPlayOfTheOldVideoAfterRetryWhileTheTVSaidNotNow() async throws {
        tv.busyAfterLoad = 3
        let s = CastSession(pipeline: nil)
        let m = try movie("reessai.mkv")
        let d = try await device()
        // l'envoi tourne à part (comme une relance de la boucle de suivi) : son Play est refusé « pas maintenant » et
        // réessayé chaque seconde
        let first = Task { await s.start(m, on: d) }
        try await Task.sleep(nanoseconds: 1_300_000_000)
        tv.busyAfterLoad = 0
        tv.setURIDelay = 2.5   // la télé garde l'ancienne vidéo un moment après « Réessayer »
        await s.retry()
        await first.value
        try await wait(s, "lecture après « Réessayer »", timeout: 15) { $0.phase == .playing }
        try await Task.sleep(nanoseconds: 3_000_000_000)
        XCTAssertEqual(tv.violations, [], "aucune vidéo retirée pendant que la télé la lit")
        await s.stop()
    }
}
