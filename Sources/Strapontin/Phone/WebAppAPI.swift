import AppKit
import CryptoKit
import Foundation
import StrapontinCore
import StrapontinMedia

/// L'API de l'app web : bibliothèque et fiches, lecture sur l'appareil (fichier tel quel ou découpe HLS),
/// lecture lancée sur le Mac ou la télé, télécommande des deux.
///
/// Appelée sur la file du serveur (jamais le fil principal) : tout ce qui touche l'app passe par `onMain`.
/// Seuls les appareils reliés arrivent ici (PhoneSite filtre).
final class WebAppAPI: @unchecked Sendable {
    typealias Request = PhoneServer.Request
    typealias Response = PhoneServer.Response

    private let lock = NSLock()
    /// Découpes en cours, par identifiant ; une seule par appareil (jeton haché).
    private var streams: [String: WebStream] = [:]
    private var streamOwner: [String: String] = [:]
    private let pipeline = FFmpegPipeline()
    let cacheDir: URL
    var log: (@Sendable (String) -> Void)?

    init() {
        cacheDir = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin/app-web", isDirectory: true)
        // découpes d'une séance précédente : plus personne ne les lira
        try? FileManager.default.removeItem(at: cacheDir)
    }

    func stopAll() {
        lock.lock(); let all = Array(streams.values); streams = [:]; streamOwner = [:]; lock.unlock()
        for s in all { s.stop() }
        DispatchQueue.global().asyncAfter(deadline: .now() + 2) { all.forEach { $0.remove() } }
    }

    func handle(_ req: Request) -> Response? {
        sweep()
        let q = req.query
        switch req.path {
        case "/api/home": return home()
        case "/api/item": return item(q["id"] ?? "")
        case "/api/now": return now()
        case "/api/tracks": return tracks(q["f"] ?? "")
        case "/api/play": return play(req)
        case "/api/progress": return progress(q)
        case "/api/watched": return watched(q)
        case "/api/subs": return subtitles(q)
        case "/api/mac": return mac(q)
        case "/api/tv": return tv(q)
        case "/img/poster", "/img/backdrop", "/img/logo": return image(req.path, q["m"] ?? "")
        case "/img/still": return still(q["f"] ?? "")
        default:
            if req.path.hasPrefix("/v/") { return direct(String(req.path.dropFirst(3))) }
            if req.path.hasPrefix("/hls/") { return hls(req.path) }
            return nil
        }
    }

    // MARK: outils

    private func onMain<T: Sendable>(_ work: @MainActor () -> T) -> T {
        if Thread.isMainThread { return MainActor.assumeIsolated(work) }
        return DispatchQueue.main.sync { MainActor.assumeIsolated(work) }
    }

    /// Attend un travail asynchrone (sonde ffmpeg…) depuis la file du serveur.
    private func wait<T: Sendable>(_ seconds: Double, _ work: @escaping @Sendable () async throws -> T) -> Result<T, Error>? {
        let box = ResultBox<T>()
        let done = DispatchSemaphore(value: 0)
        let task = Task.detached {
            do { box.r = .success(try await work()) } catch { box.r = .failure(error) }
            done.signal()
        }
        if done.wait(timeout: .now() + seconds) == .timedOut { task.cancel(); return nil }
        return box.r
    }

    private func json<T: Encodable>(_ v: T, status: Int = 200) -> Response {
        let e = JSONEncoder()
        e.outputFormatting = [.withoutEscapingSlashes]
        guard let d = try? e.encode(v) else { return .json("{\"error\":\"réponse illisible\"}", status: 500) }
        return .data(status: status, mime: "application/json; charset=utf-8", body: d)
    }

    private func fail(_ why: String, status: Int = 400) -> Response {
        json(["error": why], status: status)
    }

    private struct OK: Encodable { var ok = true; var message: String? }

    static func fileID(_ path: String) -> String {
        SHA256.hash(data: Data(path.utf8)).prefix(9).map { String(format: "%02x", $0) }.joined()
    }

    @MainActor private static func file(_ fid: String) -> MediaFile? {
        LibraryStore.shared.files.first { fileID($0.path) == fid }
    }

    @MainActor private static func owner(of path: String) -> LibraryItem? {
        LibraryStore.shared.items.first { $0.files.contains { $0.path == path } }
    }

    // MARK: bibliothèque

    struct Card: Encodable, Sendable {
        var id: String
        var kind: String
        var title: String
        var year: Int?
        var poster: String?
        var backdrop: String?
        /// 0…1 pour un titre commencé.
        var progress: Double?
        var watched: Bool
        var quality: String?
        var subtitle: String?
        var added: Double
        var lastPlayed: Double
    }

    struct Home: Encodable, Sendable {
        var mac: String
        var resume: [Card]
        var recent: [Card]
        var movies: [Card]
        var shows: [Card]
        var scanning: Bool
        var problem: String?
    }

    @MainActor private static func card(_ i: LibraryItem) -> Card {
        let m = i.media
        var progress: Double?
        var sub: String?
        if let f = i.resumeTarget, f.duration > 0 {
            progress = min(1, f.position / f.duration)
            if let s = f.season, let e = f.episode { sub = "S\(s) · É\(e)" }
        } else if i.kind == .tv {
            let seasons = Set(i.files.compactMap(\.season)).count
            sub = seasons > 1 ? "\(seasons) saisons" : "\(i.files.count) épisode\(i.files.count > 1 ? "s" : "")"
        }
        let key = m.map(\.key)
        return Card(id: i.id, kind: i.kind.rawValue, title: i.title, year: i.year,
                    poster: m?.posterPath != nil ? key.map { "/img/poster?m=\(enc($0))" } : nil,
                    backdrop: m?.backdropPath != nil ? key.map { "/img/backdrop?m=\(enc($0))" } : nil,
                    progress: progress, watched: i.allWatched, quality: i.bestQuality, subtitle: sub,
                    added: i.added, lastPlayed: i.lastPlayed)
    }

    static func enc(_ s: String) -> String {
        s.addingPercentEncoding(withAllowedCharacters: .alphanumerics.union(CharacterSet(charactersIn: "-_.~"))) ?? s
    }

    private func home() -> Response {
        let h: Home = onMain {
            let store = LibraryStore.shared
            let items = store.items
            let resume = items.filter(\.inProgress).sorted { $0.lastPlayed > $1.lastPlayed }.prefix(20).map { Self.card($0) }
            let recent = items.sorted { $0.added > $1.added }.prefix(20).map { Self.card($0) }
            let movies = items.filter { $0.kind == .movie }.sorted { $0.title.localizedCompare($1.title) == .orderedAscending }.map { Self.card($0) }
            let shows = items.filter { $0.kind == .tv }.sorted { $0.title.localizedCompare($1.title) == .orderedAscending }.map { Self.card($0) }
            return Home(mac: Host.current().localizedName ?? "Mac", resume: Array(resume), recent: Array(recent),
                        movies: movies, shows: shows, scanning: store.isScanning, problem: store.lastError ?? store.tmdbProblem)
        }
        return json(h)
    }

    struct FileInfo: Encodable, Sendable {
        var f: String
        var name: String
        var season: Int?
        var episode: Int?
        var title: String?
        var overview: String?
        var still: String?
        var position: Double
        var duration: Double
        var watched: Bool
        var size: Int64
        var quality: String?
    }

    struct Detail: Encodable, Sendable {
        var card: Card
        var overview: String?
        var tagline: String?
        var genres: [String]
        var runtime: Int?
        var rating: Double?
        var certification: String?
        var logo: String?
        var cast: [String]
        var files: [FileInfo]
        /// Le fichier que « Lire » lance (reprise ou prochain épisode) et sa position de départ.
        var next: String?
        var nextStart: Double
    }

    private func item(_ id: String) -> Response {
        let d: Detail? = onMain {
            let store = LibraryStore.shared
            guard let i = store.item(id: id) ?? store.resolve(id) else { return nil }
            let m = i.media
            let files = i.files.map { f in
                FileInfo(f: Self.fileID(f.path), name: f.fileName, season: f.season, episode: f.episode, title: f.episodeTitle,
                         overview: f.episodeOverview, still: f.stillPath != nil ? "/img/still?f=\(Self.fileID(f.path))" : nil,
                         position: f.position, duration: f.duration, watched: f.watched, size: f.size, quality: f.quality)
            }
            let next = i.resumeTarget ?? i.nextUp
            let start = next.map { f in Watch.key(of: f).map(Watch.resume) ?? (f.watched ? 0 : f.position) } ?? 0
            return Detail(card: Self.card(i), overview: m?.overview, tagline: m?.tagline, genres: m?.genres ?? [], runtime: m?.runtime,
                          rating: m?.rating, certification: m?.certification,
                          logo: m?.logoPath != nil ? m.map { "/img/logo?m=\(Self.enc($0.key))" } : nil,
                          cast: (m?.cast ?? []).prefix(8).map(\.name), files: files,
                          next: next.map { Self.fileID($0.path) }, nextStart: start)
        }
        guard let d else { return fail("Ce titre n'est plus dans la bibliothèque.", status: 404) }
        return json(d)
    }

    private func image(_ path: String, _ key: String) -> Response {
        let found: (local: URL?, remote: URL?)? = onMain {
            let store = LibraryStore.shared
            guard let m = store.media[key] else { return nil }
            switch path {
            case "/img/poster": return (store.posterURL(m), TMDbClient.imageURL(m.posterPath, size: "w342"))
            case "/img/backdrop": return (store.backdropURL(m), TMDbClient.imageURL(m.backdropPath, size: "w1280"))
            default: return (nil, TMDbClient.imageURL(m.logoPath, size: "w500"))
            }
        }
        guard let found else { return .notFound }
        if let l = found.local, FileManager.default.fileExists(atPath: l.path) { return .file(l, mime: "image/jpeg") }
        // pas encore en cache sur le Mac : l'appareil la prend chez TMDb
        if let r = found.remote { return .redirect(r.absoluteString) }
        return .notFound
    }

    private func still(_ fid: String) -> Response {
        let p: String? = onMain { Self.file(fid)?.stillPath }
        guard let u = TMDbClient.imageURL(p, size: "w300") else { return .notFound }
        return .redirect(u.absoluteString)
    }

    // MARK: lecture

    struct Track: Encodable, Sendable { var index: Int; var label: String; var text: Bool; var isDefault: Bool }
    struct Tracks: Encodable, Sendable { var audio: [Track]; var subtitles: [Track] }

    private func tracks(_ fid: String) -> Response {
        guard let path = onMain({ Self.file(fid)?.path }) else { return fail("Fichier introuvable.", status: 404) }
        let source = CastMedia.Source.file(URL(fileURLWithPath: path))
        guard let r = wait(20, { [pipeline] in try await pipeline.tracks(source) }) else { return fail("Le Mac met trop de temps à lire les pistes.", status: 504) }
        switch r {
        case .failure(let e): return fail("Pistes illisibles : \(e.localizedDescription)", status: 500)
        case .success(let list):
            var subs = list.filter { $0.kind == .subtitle }.map { Track(index: $0.index, label: $0.label, text: $0.isText, isDefault: $0.isDefault) }
            if onMain({ CastController.sidecarSubtitle(for: URL(fileURLWithPath: path)) }) != nil {
                subs.insert(Track(index: -1, label: "Fichier SRT à côté de la vidéo", text: true, isDefault: false), at: 0)
            }
            return json(Tracks(audio: list.filter { $0.kind == .audio }.map { Track(index: $0.index, label: $0.label, text: false, isDefault: $0.isDefault) },
                               subtitles: subs))
        }
    }

    struct Playback: Encodable, Sendable {
        var mode: String
        var url: String
        /// Position dans le fichier du temps 0 de la vidéo servie.
        var origin: Double
        var duration: Double?
        var title: String
        var subtitle: String?
        var f: String
        var item: String?
        /// Fichier suivant (épisode) pour enchaîner.
        var next: String?
        /// Ce que la découpe fait (« son converti en AAC »…), pour le dire.
        var note: String?
    }

    private func play(_ req: Request) -> Response {
        let q = req.query
        let fid = q["f"] ?? ""
        let to = q["to"] ?? "here"
        let start = Double(q["t"] ?? "") ?? -1
        let audio = Int(q["audio"] ?? "")
        struct Found: Sendable { var file: MediaFile; var item: LibraryItem? }
        guard let found: Found = onMain({ Self.file(fid).map { Found(file: $0, item: Self.owner(of: $0.path)) } }) else {
            return fail("Ce fichier n'est plus dans la bibliothèque.", status: 404)
        }
        guard FileManager.default.fileExists(atPath: found.file.path) else {
            return fail("Le fichier n'est plus sur le disque du Mac (disque débranché ?).", status: 404)
        }
        if to == "mac" || to.hasPrefix("tv:") { return playElsewhere(found.file, item: found.item, to: to, start: start) }
        return playHere(found.file, item: found.item, start: start, audio: audio, device: req.deviceToken.map(Self.fileID) ?? "?")
    }

    /// Lancé sur le Mac ou la télé : la même file d'épisodes que le bouton « Lire » du Mac.
    private func playElsewhere(_ f: MediaFile, item: LibraryItem?, to: String, start: Double) -> Response {
        let r: String? = onMain {
            let title = item?.title ?? f.guessTitle
            var files = [f]
            if let item, item.kind == .tv, let idx = item.files.firstIndex(where: { $0.path == f.path }) { files = Array(item.files[idx...]) }
            var queue = files.enumerated().map { i, x in PlayItem(file: x, title: title, resume: true) }
            if start >= 0 { queue[0].start = start }
            if to == "mac" {
                PlayerController.play(queue)
                NSAppActivate()
                return nil
            }
            let id = String(to.dropFirst(3))
            guard let tv = CastController.shared.devices.first(where: { $0.id == id }) else {
                return "Cette télé n'est plus visible sur le réseau. Allume-la, puis réessaie."
            }
            CastController.shared.castItems(queue, to: tv)
            return nil
        }
        if let r { return fail(r, status: 404) }
        return json(OK())
    }

    private func playHere(_ f: MediaFile, item: LibraryItem?, start: Double, audio: Int?, device: String) -> Response {
        let url = URL(fileURLWithPath: f.path)
        var resume = start
        if resume < 0 {
            resume = onMain { Watch.key(of: f).map(Watch.resume) ?? (f.watched ? 0 : f.position) }
        }
        let title = item?.title ?? f.guessTitle
        let subtitle = f.season.flatMap { s in f.episode.map { "Saison \(s), épisode \($0)" + (f.episodeTitle.map { " · \($0)" } ?? "") } }
        let next: String? = {
            guard let item, item.kind == .tv, let i = item.files.firstIndex(where: { $0.path == f.path }), i + 1 < item.files.count else { return nil }
            return Self.fileID(item.files[i + 1].path)
        }()
        let fid = Self.fileID(f.path)
        guard let probed = wait(25, { [pipeline] in try await pipeline.probe(.file(url), audioIndex: audio) }) else {
            return fail("Le Mac met trop de temps à ouvrir ce fichier.", status: 504)
        }
        let format: MediaFormat
        switch probed {
        case .failure(let e): return fail("Fichier illisible : \(e.localizedDescription)", status: 500)
        case .success(let fm): format = fm
        }
        var p = Playback(mode: "direct", url: "/v/\(fid)", origin: 0, duration: format.duration ?? (f.duration > 0 ? f.duration : nil),
                         title: title, subtitle: subtitle, f: fid, item: item?.id, next: next)
        if WebStream.playsDirectly(format), audio == nil {
            p.url += "#t=\(Int(resume))"
            log?("app web : \(f.fileName) servi tel quel")
            return json(p)
        }
        // découpe HLS à partir de la position
        let plan = WebStream.plan(for: format, audioIndex: audio)
        let sid = UUID().uuidString.lowercased().replacingOccurrences(of: "-", with: "").prefix(12)
        let s = WebStream(id: String(sid), dir: cacheDir.appendingPathComponent(String(sid), isDirectory: true), start: max(0, resume))
        lock.lock()
        let previous = streamOwner.filter { $0.value == device }.compactMap { streams[$0.key] }
        for o in previous { streams[o.id] = nil; streamOwner[o.id] = nil }
        streams[s.id] = s
        streamOwner[s.id] = device
        lock.unlock()
        for o in previous { o.stop(); DispatchQueue.global().asyncAfter(deadline: .now() + 2) { o.remove() } }
        s.run(file: url, plan: plan)
        // le navigateur ne doit pas recevoir une liste vide : on attend le premier segment
        let deadline = Date().addingTimeInterval(30)
        while Date() < deadline, s.failure == nil {
            if s.origin != nil, FileManager.default.fileExists(atPath: s.dir.appendingPathComponent("s00000.m4s").path) { break }
            if s.finished { break }
            Thread.sleep(forTimeInterval: 0.1)
        }
        if let why = s.failure { return fail("Le Mac n'arrive pas à préparer cette vidéo : \(why)", status: 500) }
        guard s.origin != nil else { s.stop(); return fail("Le Mac met trop de temps à préparer cette vidéo.", status: 504) }
        p.mode = "hls"
        p.url = "/hls/\(s.id)/index.m3u8"
        p.origin = s.origin ?? 0
        var notes: [String] = []
        if plan.videoMode == 1 { notes.append("image réencodée en H.264 par le Mac") }
        if plan.audioMode != 0, let a = format.audioCodec { notes.append("son \(CastPlanner.codecName(a)) converti en AAC") }
        p.note = notes.isEmpty ? nil : notes.joined(separator: ", ")
        log?("app web : \(f.fileName) découpé en HLS à \(Int(p.origin)) s\(p.note.map { " (\($0))" } ?? "")")
        return json(p)
    }

    private func direct(_ fid: String) -> Response {
        let path: String? = onMain { Self.file(fid)?.path }
        guard let path else { return .notFound }
        return .file(URL(fileURLWithPath: path), mime: "video/mp4")
    }

    private func hls(_ path: String) -> Response {
        let parts = path.split(separator: "/")   // hls, id, fichier
        guard parts.count == 3 else { return .notFound }
        let id = String(parts[1]), name = String(parts[2])
        guard !name.contains(".."), name.allSatisfy({ $0.isLetter || $0.isNumber || $0 == "." }) else { return .notFound }
        lock.lock(); let s = streams[id]; lock.unlock()
        guard let s else { return .notFound }
        s.touch(name)
        if name == "index.m3u8" {
            guard let d = s.playlist() else { return .notFound }
            return .data(status: 200, mime: "application/vnd.apple.mpegurl", body: d)
        }
        let url = s.dir.appendingPathComponent(name)
        // segment pas encore écrit (le lecteur est en avance) : on attend un peu plutôt que de dire 404
        let deadline = Date().addingTimeInterval(15)
        while !FileManager.default.fileExists(atPath: url.path), Date() < deadline, !s.finished { Thread.sleep(forTimeInterval: 0.1) }
        return .file(url, mime: "video/mp4")
    }

    /// Découpes abandonnées (onglet fermé, téléphone verrouillé longtemps) : arrêtées et effacées.
    private func sweep() {
        lock.lock()
        let dead = streams.values.filter { $0.idle }
        for s in dead { streams[s.id] = nil; streamOwner[s.id] = nil }
        lock.unlock()
        for s in dead { s.stop(); DispatchQueue.global().asyncAfter(deadline: .now() + 2) { s.remove() } }
    }

    /// Sous-titres en WebVTT, recalés sur la vidéo servie (`origin` : position du temps 0 dans le fichier).
    private func subtitles(_ q: [String: String]) -> Response {
        let fid = q["f"] ?? ""
        let index = Int(q["i"] ?? "") ?? -1
        let origin = Double(q["origin"] ?? "") ?? 0
        guard let path = onMain({ Self.file(fid)?.path }) else { return .notFound }
        let url = URL(fileURLWithPath: path)
        let data: Data?
        if index < 0 {
            data = onMain({ CastController.sidecarSubtitle(for: url) }).flatMap { try? Data(contentsOf: $0) }
        } else {
            guard let r = wait(60, { [pipeline] in try await pipeline.subtitleSRT(.file(url), index: index) }) else {
                return fail("Le Mac met trop de temps à extraire ces sous-titres.", status: 504)
            }
            if case .failure(let e) = r { return fail("Sous-titres illisibles : \(e.localizedDescription)", status: 500) }
            data = try? r.get()
        }
        guard let data, let text = SRT.decode(data) else { return fail("Sous-titres vides.", status: 404) }
        let cues = SRT.retime(SRT.parse(text), offset: -origin, ratio: 1)
        return .data(status: 200, mime: "text/vtt; charset=utf-8", body: Data(WebVTT.write(cues).utf8))
    }

    private func progress(_ q: [String: String]) -> Response {
        let fid = q["f"] ?? ""
        guard let t = Double(q["t"] ?? ""), let d = Double(q["d"] ?? ""), t >= 0, d > 0 else { return fail("Position illisible.") }
        let done = q["done"] == "1"
        onMain {
            guard let f = Self.file(fid) else { return }
            LibraryStore.shared.saveProgress(path: f.path, position: t, duration: d, finished: done || t > d - 30, creditsStart: nil)
            if let k = Watch.key(of: f) { Watch.save(k, position: t, duration: d, finished: done || t > d - 30, playedPath: f.path) }
        }
        return json(OK())
    }

    private func watched(_ q: [String: String]) -> Response {
        let w = q["w"] != "0"
        let ok: Bool = onMain {
            let store = LibraryStore.shared
            if let id = q["id"], let i = store.item(id: id) { store.setWatched(i.files.map(\.path), w); return true }
            if let f = q["f"].flatMap(Self.file) { store.setWatched([f.path], w); return true }
            return false
        }
        return ok ? json(OK()) : fail("Introuvable.", status: 404)
    }

    // MARK: télécommande

    struct MacState: Encodable, Sendable {
        var title: String
        var subtitle: String?
        var position: Double
        var duration: Double
        var paused: Bool
        var volume: Double
        var muted: Bool
        var hasNext: Bool
        var hasPrevious: Bool
        var live: Bool
        var audio: [Track]
        var subtitles: [Track]
    }

    struct TVState: Encodable, Sendable {
        var device: String
        var title: String
        var subtitle: String?
        var phase: String
        var message: String?
        var position: Double
        var duration: Double?
        var volume: Int?
        var muted: Bool
        var hasNext: Bool
        var hasPrevious: Bool
        var audio: [Track]
        var subtitles: [Track]
    }

    struct Device: Encodable, Sendable { var id: String; var name: String; var asleep: Bool }
    struct Now: Encodable, Sendable { var mac: MacState?; var tv: TVState?; var devices: [Device]; var scanning: Bool }

    private func now() -> Response {
        let n: Now = onMain {
            var m: MacState?
            if let c = PlayerController.current {
                let s = c.model
                m = MacState(title: s.title, subtitle: s.subtitle, position: s.position, duration: s.duration, paused: s.paused,
                             volume: s.volume, muted: s.muted, hasNext: s.hasNext, hasPrevious: s.hasPrevious, live: s.live != nil,
                             audio: s.audioTracks.map { Track(index: $0.id, label: $0.label, text: false, isDefault: $0.selected) },
                             subtitles: s.subTracks.map { Track(index: $0.id, label: $0.label, text: true, isDefault: $0.selected) })
            }
            let cc = CastController.shared
            let session = cc.session
            var t: TVState?
            if let media = session.media, let d = session.device, session.phase != .idle {
                let (phase, message) = Self.describe(session.phase)
                let n = cc.hasNeighbours
                let chosen: Int? = { if case .embedded(let i) = session.subtitleChoice { return i }; return nil }()
                t = TVState(device: d.name, title: media.title, subtitle: media.subtitle, phase: phase, message: message ?? session.notice,
                            position: session.position, duration: session.duration, volume: session.volume, muted: session.muted,
                            hasNext: n.next, hasPrevious: n.previous,
                            audio: session.tracks.filter { $0.kind == .audio }.map { Track(index: $0.index, label: $0.label, text: false, isDefault: $0.index == media.format?.audioIndex) },
                            subtitles: session.tracks.filter { $0.kind == .subtitle && $0.isText }.map { Track(index: $0.index, label: $0.label, text: true, isDefault: $0.index == chosen) })
            }
            let devices = cc.devices.filter { $0.dlna != nil || $0.standby }.map { Device(id: $0.id, name: $0.name, asleep: $0.standby) }
            return Now(mac: m, tv: t, devices: devices, scanning: cc.scanning)
        }
        return json(n)
    }

    static func describe(_ p: CastSession.Phase) -> (String, String?) {
        switch p {
        case .idle: return ("idle", nil)
        case .preparing(let s): return ("preparing", s)
        case .playing: return ("playing", nil)
        case .paused: return ("paused", nil)
        case .buffering: return ("buffering", "Chargement…")
        case .ended: return ("ended", "Terminé")
        case .failed(let e): return ("failed", e.localizedDescription)
        case .reconnecting: return ("reconnecting", "La télé ne répond plus : nouvel essai…")
        }
    }

    private func mac(_ q: [String: String]) -> Response {
        let what = q["do"] ?? ""
        let v = Double(q["v"] ?? "")
        let r: String? = onMain {
            guard let c = PlayerController.current else { return "Rien ne joue sur le Mac." }
            switch what {
            case "pause": c.togglePause()
            case "seek": guard let v else { return "Position illisible." }; c.seek(to: v)
            case "skip": guard let v else { return "Durée illisible." }; c.seek(by: v)
            case "volume": guard let v else { return "Volume illisible." }; c.setVolume(v)
            case "mute": c.toggleMute()
            case "next": c.playNext()
            case "previous": c.playPrevious()
            case "fullscreen": c.toggleFullScreen()
            case "close": c.close()
            case "audio":
                guard let i = v.map(Int.init), let t = c.model.audioTracks.first(where: { $0.id == i }) else { return "Piste introuvable." }
                c.select(t, type: "audio")
            case "sub":
                if let i = v.map(Int.init), i >= 0 {
                    guard let t = c.model.subTracks.first(where: { $0.id == i }) else { return "Sous-titres introuvables." }
                    c.select(t, type: "sub")
                } else { c.select(nil, type: "sub") }
            default: return "Commande inconnue."
            }
            return nil
        }
        if let r { return fail(r, status: 409) }
        return json(OK())
    }

    private func tv(_ q: [String: String]) -> Response {
        let what = q["do"] ?? ""
        let v = Double(q["v"] ?? "")
        let r: String? = onMain {
            let cc = CastController.shared
            let s = cc.session
            if what == "scan" { Task { await cc.scan() }; return nil }
            guard s.device != nil else { return "Rien n'est envoyé à une télé." }
            switch what {
            case "pause": Task { await s.togglePause() }
            case "seek": guard let v else { return "Position illisible." }; Task { await s.seek(to: v) }
            case "skip": guard let v else { return "Durée illisible." }; Task { await s.skip(v) }
            case "volume": guard let v else { return "Volume illisible." }; Task { await s.setVolume(Int(v)) }
            case "mute": Task { await s.toggleMute() }
            case "next": Task { await s.step(1) }
            case "previous": Task { await s.step(-1) }
            case "retry": Task { await s.retry() }
            case "stop": Task { await s.stop() }
            case "audio": guard let v else { return "Piste illisible." }; Task { await s.setAudioTrack(Int(v)) }
            case "sub":
                if let v, v >= 0 { Task { await s.setSubtitles(.embedded(Int(v))) } } else { Task { await s.setSubtitles(.none) } }
            default: return "Commande inconnue."
            }
            return nil
        }
        if let r { return fail(r, status: 409) }
        return json(OK())
    }
}

/// Résultat d'un travail asynchrone attendu depuis la file du serveur.
private final class ResultBox<T>: @unchecked Sendable { var r: Result<T, Error>? }

/// Met l'app Mac au premier plan (lecture lancée depuis l'app web).
@MainActor private func NSAppActivate() {
    NSApplication.shared.activate(ignoringOtherApps: true)
}
