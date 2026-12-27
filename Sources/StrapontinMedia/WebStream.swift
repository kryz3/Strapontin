import CRemux
import Foundation
import StrapontinCore

/// Une vidéo découpée en HLS (fMP4) pour le lecteur d'un navigateur (app web), à partir d'une position.
///
/// La découpe tourne sur son propre fil et ne court pas plus de `ahead` secondes devant ce que le navigateur a
/// demandé ; les segments déjà loin derrière sont effacés (un film 4K ne finit pas en entier sur le disque). Sans
/// requête pendant `idleLimit` secondes, elle s'arrête d'elle-même.
public final class WebStream: @unchecked Sendable {
    public struct Plan: Sendable, Equatable {
        /// 0 : image recopiée ; 1 : réencodée en H.264.
        public var videoMode: Int32
        /// 0 : son recopié (CR_AUDIO_COPY) ; 2 : converti en AAC (CR_AUDIO_AAC).
        public var audioMode: Int32
        public var audioIndex: Int?
        public init(videoMode: Int32, audioMode: Int32, audioIndex: Int?) {
            self.videoMode = videoMode; self.audioMode = audioMode; self.audioIndex = audioIndex
        }
    }

    public static let segmentSeconds = 4.0
    public let id: String
    public let dir: URL
    public let start: Double
    public var ahead: Double = 120
    public var idleLimit: TimeInterval = 120

    private let lock = NSLock()
    private var _origin: Double?
    private var _written: Double = 0
    private var _finished = false
    private var _failure: String?
    private var requested: Double = 0
    private var lastAccess = Date()
    private let cancel = UnsafeMutablePointer<Int32>.allocate(capacity: 1)

    public init(id: String, dir: URL, start: Double) {
        self.id = id
        self.dir = dir
        self.start = start
        cancel.pointee = 0
    }

    deinit { cancel.deallocate() }

    /// Position dans le fichier du temps 0 du flux (connue au premier paquet).
    public var origin: Double? { lock.lock(); defer { lock.unlock() }; return _origin }
    public var written: Double { lock.lock(); defer { lock.unlock() }; return _written }
    public var finished: Bool { lock.lock(); defer { lock.unlock() }; return _finished }
    public var failure: String? { lock.lock(); defer { lock.unlock() }; return _failure }
    public var idle: Bool { lock.lock(); defer { lock.unlock() }; return Date().timeIntervalSince(lastAccess) > idleLimit }

    /// Lance la découpe (revient tout de suite).
    public func run(file: URL, plan: Plan) {
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let t = Thread { [self] in
            var err = [CChar](repeating: 0, count: 256)
            let opaque = Unmanaged.passUnretained(self).toOpaque()
            let r: Int32 = file.path.withCString { url in
                dir.path.withCString { d in
                    var o = cr_options(url: url, headers: nil, user_agent: nil, start: start,
                                       audio_index: Int32(plan.audioIndex ?? -1), audio_mode: plan.audioMode, live: 0,
                                       video_mode: plan.videoMode)
                    return cr_hls(&o, d, Self.segmentSeconds, { opaque, origin, written in
                        guard let opaque else { return -1 }
                        return Unmanaged<WebStream>.fromOpaque(opaque).takeUnretainedValue().pace(origin: origin, written: written)
                    }, opaque, cancel, &err, Int32(err.count))
                }
            }
            lock.lock()
            _finished = true
            if r != 0, cancel.pointee == 0 { _failure = String(cString: err) }
            lock.unlock()
        }
        t.qualityOfService = .userInitiated
        t.name = "Strapontin app web \(id)"
        t.start()
    }

    /// Appelé par la découpe : bloque tant qu'elle est trop loin devant le navigateur.
    private func pace(origin: Double, written: Double) -> Int32 {
        lock.lock()
        _origin = origin
        _written = written
        lock.unlock()
        while cancel.pointee == 0 {
            lock.lock()
            let limit = requested + ahead
            let abandoned = Date().timeIntervalSince(lastAccess) > idleLimit
            lock.unlock()
            if abandoned { return -1 }
            if written <= limit { return 0 }
            Thread.sleep(forTimeInterval: 0.25)
        }
        return -1
    }

    /// Le navigateur demande un fichier du flux : on note où il en est et on efface ce qui est loin derrière.
    public func touch(_ name: String) {
        lock.lock()
        lastAccess = Date()
        var segment: Int?
        if name.hasPrefix("s"), name.hasSuffix(".m4s"), let n = Int(name.dropFirst().dropLast(4)) {
            segment = n
            requested = max(requested, Double(n + 1) * Self.segmentSeconds)
        }
        lock.unlock()
        guard let n = segment, n > 75 else { return }
        // cinq minutes derrière : effacé (reculer plus loin relance une découpe à cette position)
        for k in max(0, n - 90)..<(n - 75) {
            try? FileManager.default.removeItem(at: dir.appendingPathComponent(String(format: "s%05d.m4s", k)))
        }
    }

    /// Plage (en secondes du flux) encore disponible sans relancer la découpe.
    public var keptFrom: Double {
        lock.lock(); defer { lock.unlock() }
        let n = Int(requested / Self.segmentSeconds) - 1
        return n > 75 ? Double(n - 75) * Self.segmentSeconds : 0
    }

    public func stop() {
        cancel.pointee = 1
        lock.lock(); lastAccess = .distantPast; lock.unlock()
    }

    /// Efface le dossier (après `stop`).
    public func remove() { try? FileManager.default.removeItem(at: dir) }

    /// Le liste de lecture, avec « commencer au début » (sinon Safari part du bord d'une liste qui s'allonge).
    public func playlist() -> Data? {
        guard let d = try? Data(contentsOf: dir.appendingPathComponent("index.m3u8")),
              var s = String(data: d, encoding: .utf8) else { return nil }
        if !s.contains("#EXT-X-START"), let r = s.range(of: "#EXTM3U\n") {
            s.replaceSubrange(r, with: "#EXTM3U\n#EXT-X-START:TIME-OFFSET=0,PRECISE=YES\n")
        }
        return Data(s.utf8)
    }

    // MARK: choix

    /// Ce qu'un navigateur lit tel quel : MP4 en H.264 avec son AAC (ou sans son). Le reste passe par la découpe.
    public static func playsDirectly(_ f: MediaFormat) -> Bool {
        f.container == "mp4" && f.videoCodec == "h264" && (f.audioCodec == nil || f.audioCodec == "aac" || f.audioCodec == "mp3")
    }

    /// Image recopiée si H.264 ou HEVC (le HEVC part en fMP4 hvc1), sinon réencodée ; son AAC recopié, le reste
    /// converti en AAC stéréo (Safari ne lit ni DTS ni TrueHD, Chrome ni AC-3).
    public static func plan(for f: MediaFormat, audioIndex: Int?) -> Plan {
        let video: Int32 = ["h264", "hevc"].contains(f.videoCodec ?? "") || f.videoCodec == nil ? 0 : 1
        let audio: Int32 = f.audioCodec == nil || f.audioCodec == "aac" ? 0 : 2   // CR_AUDIO_COPY, CR_AUDIO_AAC
        return Plan(videoMode: video, audioMode: audio, audioIndex: audioIndex ?? f.audioIndex)
    }
}
