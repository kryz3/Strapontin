import Combine
import Foundation

/// La séance de cast en cours (une seule à la fois) : ce que la télé lit, son état réel lu sur elle, et les commandes.
/// La télécommande de l'app ne parle qu'à elle.
@MainActor
public final class CastSession: ObservableObject {
    public enum Phase: Equatable {
        case idle
        /// Ce qu'on fait, dit en clair (« Lecture du fichier… », « Envoi à la télé… »).
        case preparing(String)
        case playing, paused, buffering
        case ended
        case failed(CastError)
        /// La télé ne répond plus : nouvel essai en cours.
        case reconnecting
    }

    @Published public private(set) var phase: Phase = .idle
    @Published public private(set) var device: CastDevice?
    @Published public private(set) var media: CastMedia?
    @Published public private(set) var plan: CastPlan?
    /// Position et durée réelles (lues sur la télé ; en conversion, décalées du point de départ).
    @Published public private(set) var position: Double = 0
    @Published public private(set) var duration: Double?
    @Published public private(set) var volume: Int?
    @Published public private(set) var muted = false
    /// La télé est venue chercher la vidéo (preuve qu'elle la lit vraiment).
    @Published public private(set) var fetched = false

    public let server: CastServer
    let pipeline: MediaPipeline?
    let makeRenderer: @Sendable (CastDevice) -> CastRenderer?
    private var renderer: CastRenderer?
    private var published: URL?
    private var captionsURL: URL?
    /// En conversion : la position de départ du flux en cours (la télé compte depuis 0).
    private var offset: Double = 0
    private var poll: Task<Void, Never>?
    private var failures = 0
    private var startedAt = Date()
    /// Délai pour que la télé vienne chercher la vidéo, avant de dire qu'elle ne vient pas (pare-feu, autre réseau).
    var fetchDeadline: TimeInterval = 15
    /// Prévenu à chaque seconde (pour enregistrer la position de reprise).
    public var onProgress: ((CastMedia, Double, Double?) -> Void)?
    /// Média suivant / précédent (épisode suivant, chaîne ±), fourni par l'app.
    public var neighbour: ((CastMedia, Int) -> CastMedia?)?

    public init(server: CastServer = CastServer(), pipeline: MediaPipeline?,
                makeRenderer: @escaping @Sendable (CastDevice) -> CastRenderer? = { d in
                    d.dlna.map { DLNAControl($0, samsung: d.isSamsung) }
                }) {
        self.server = server
        self.pipeline = pipeline
        self.makeRenderer = makeRenderer
        server.onEvent = { [weak self] e in
            if case .fetched(_, _, let method, _) = e, method == "GET" {
                Task { @MainActor in self?.fetched = true }
            }
        }
    }

    public var isActive: Bool {
        switch phase { case .idle, .ended, .failed: return false; default: return true }
    }

    // MARK: lancer

    /// Envoie `media` à `device` (remplace ce qui passait).
    public func start(_ media: CastMedia, on device: CastDevice) async {
        await teardown(keepDevice: true)
        self.device = device
        self.media = media
        self.position = media.startAt
        self.duration = media.format?.duration
        guard let r = makeRenderer(device) else { fail(.notSupported("recevoir une vidéo")); return }
        renderer = r
        do {
            try server.start()
        } catch {
            fail(.localNetworkDenied); return
        }
        server.allowedHost = device.host
        server.hostAddress = LocalAddress.toward(device.host) ?? "127.0.0.1"
        var m = media
        // une chaîne en direct n'est pas lue d'abord : une connexion de plus chez le fournisseur pourrait être refusée
        // (abonnement à une connexion) ; un flux HLS se reconnaît à son adresse
        if m.format == nil, case .live(let u, _) = m.source {
            let hls = u.pathExtension.lowercased() == "m3u8"
            m.format = MediaFormat(container: hls ? "hls" : "mpegts", videoCodec: nil, audioCodec: nil, isHLS: hls)
            self.media = m
        }
        if m.format == nil, let pipeline {
            phase = .preparing(m.isLive ? "Ouverture de la chaîne…" : "Lecture du fichier…")
            do {
                m.format = try await pipeline.probe(m.source, audioIndex: nil)
            } catch {
                if case .file = m.source { fail(.sourceFailed(error.localizedDescription)); return }
                // flux : on le relaiera tel quel, la télé dira si elle le lit
            }
            self.media = m
            self.duration = m.format?.duration
        }
        switch CastPlanner.plan(m, for: device.capabilities) {
        case .failure(.video(let codec)):
            fail(.conversionUnsupported("la vidéo \(codec)")); return
        case .success(let p):
            plan = p
            if p.isConverted && pipeline == nil { fail(.conversionUnsupported(p.reason)); return }
        }
        if let sub = m.subtitleFile, device.capabilities.subtitles != .none, let data = try? Data(contentsOf: sub) {
            captionsURL = server.publish(.data(data, mime: "text/srt"), name: "sous-titres.srt")
        }
        await send(at: m.startAt)
    }

    /// Publie la vidéo (depuis `start` secondes s'il faut la convertir) et la donne à la télé.
    private func send(at start: Double) async {
        guard let media, let plan, let device, let renderer else { return }
        if let published { server.unpublish(published) }
        fetched = false
        phase = .preparing("Envoi à \(device.name)…")
        let url: URL
        let name = Self.fileName(media.title, plan: plan)
        switch plan.route {
        case .serveFile:
            guard case .file(let f) = media.source else { return }
            url = server.publish(.file(f, mime: plan.mime, captions: captionsURL), name: name)
            offset = 0
        case .relay:
            let (u, h, live) = Self.stream(media.source)
            url = server.publish(.stream(mime: plan.mime, exclusive: true, captions: captionsURL) { sink, _ in
                try await StreamRelay.run(u, headers: h, live: live, into: sink)
            }, name: name)
            offset = 0
        case .convert(let audio, _):
            guard let pipeline else { return }
            let source = media.source
            let idx = media.format?.audioIndex
            let from = media.isLive ? 0 : start
            url = server.publish(.stream(mime: plan.mime, exclusive: true, captions: captionsURL) { sink, _ in
                try await pipeline.convert(source, start: from, audio: audio, audioIndex: idx, into: sink)
            }, name: name)
            offset = from
        }
        published = url
        do {
            try await renderer.load(url, mime: plan.mime, title: media.title, duration: media.format?.duration,
                                    captions: captionsURL, artwork: media.artwork, byteSeek: plan.byteSeek)
            try await renderer.play()
        } catch let f as UPnPFault where f.code == 714 && plan.route == .serveFile && pipeline != nil {
            // la télé refuse ce type de fichier : on le lui recoupe en MPEG-TS, ce qu'elles lisent toutes
            let audio: CastPlan.AudioAction = media.format?.audioCodec == nil ? .none : .copy
            self.plan = CastPlan(route: .convert(audio: audio, video: .copy), mime: "video/mpeg", byteSeek: false, seekable: true,
                                 reason: "la télé refuse le \(media.format?.container ?? "fichier") : recoupé en MPEG-TS")
            await send(at: start)
            return
        } catch {
            fail(map(error)); return
        }
        // fichier servi tel quel : on demande à la télé d'aller à la position de reprise
        if plan.byteSeek, start > 1 {
            try? await Task.sleep(nanoseconds: 1_500_000_000)
            try? await renderer.seek(to: start)
        }
        startedAt = Date()
        failures = 0
        phase = .buffering
        startPolling()
    }

    static func fileName(_ title: String, plan: CastPlan) -> String {
        let base = title.components(separatedBy: CharacterSet.alphanumerics.inverted).filter { !$0.isEmpty }.joined(separator: "-")
        let ext: String
        switch plan.mime {
        case "video/x-matroska": ext = "mkv"
        case "video/mp4": ext = "mp4"
        case "video/avi": ext = "avi"
        default: ext = "ts"
        }
        return (base.isEmpty ? "video" : String(base.prefix(60))) + "." + ext
    }

    static func stream(_ s: CastMedia.Source) -> (URL, [String: String], Bool) {
        switch s {
        case .vod(let u, let h): return (u, h, false)
        case .live(let u, let h): return (u, h, true)
        case .file(let u): return (u, [:], false)
        }
    }

    // MARK: état réel

    private func startPolling() {
        poll?.cancel()
        poll = Task { [weak self] in
            while !Task.isCancelled {
                await self?.refresh()
                try? await Task.sleep(nanoseconds: 1_000_000_000)
            }
        }
    }

    func refresh() async {
        guard let renderer, let device else { return }
        do {
            let s = try await renderer.status()
            failures = 0
            if case .reconnecting = phase { phase = .buffering }
            if let p = s.position { position = offset + p }
            if let d = s.duration, d > 0, plan?.byteSeek == true || duration == nil { duration = plan?.byteSeek == true ? d : (duration ?? d) }
            if let v = s.volume { volume = v }
            if let m = s.muted { muted = m }
            switch s.state {
            case .playing: phase = .playing
            case .paused: phase = .paused
            case .transitioning: phase = .buffering
            case .stopped, .noMedia:
                let elapsed = Date().timeIntervalSince(startedAt)
                if let d = duration, position > d - 15 {
                    phase = .ended
                    poll?.cancel()
                } else if elapsed > fetchDeadline, !fetched {
                    fail(.neverFetched(device.name))
                } else if elapsed > 8, fetched, case .playing = phase {
                    // la télé s'est arrêtée d'elle-même au milieu : arrêt sur la télé (touche Stop, Retour)
                    phase = .ended
                    poll?.cancel()
                } else if elapsed > 25 {
                    fail(.formatRefused(device.name, detail: "elle s'est arrêtée sans lire"))
                }
            case .unknown: break
            }
            if case .buffering = phase, !fetched, Date().timeIntervalSince(startedAt) > fetchDeadline {
                fail(.neverFetched(device.name))
            }
            if let media { onProgress?(media, position, duration) }
        } catch {
            failures += 1
            if failures >= 3 { phase = .reconnecting }
            if failures >= 30 { fail(.deviceUnreachable(device.name)) }
        }
    }

    private func map(_ error: Error) -> CastError {
        let name = device?.name ?? "La télé"
        if let f = error as? UPnPFault {
            if [714, 716, 501].contains(f.code) { return .formatRefused(name, detail: f.meaning) }
            return .formatRefused(name, detail: f.meaning)
        }
        if let e = error as? URLError {
            switch e.code {
            case .cannotConnectToHost, .timedOut, .networkConnectionLost, .cannotFindHost, .notConnectedToInternet:
                return .deviceUnreachable(name)
            default: return .connectionLost(name)
            }
        }
        return .connectionLost(name)
    }

    private func fail(_ e: CastError) {
        phase = .failed(e)
        poll?.cancel()
    }

    // MARK: commandes

    public func togglePause() async {
        guard let renderer else { return }
        do {
            if case .playing = phase { try await renderer.pause(); phase = .paused }
            else { try await renderer.play(); phase = .playing }
        } catch { fail(map(error)) }
    }

    /// Aller à `t` secondes : la télé avance d'elle-même (fichier servi), sinon on relance la conversion à `t`.
    public func seek(to t: Double) async {
        guard let plan, plan.seekable, let renderer else { return }
        let target = max(0, duration.map { min(t, $0 - 2) } ?? t)
        position = target
        if plan.byteSeek {
            do { try await renderer.seek(to: target) } catch {
                // certaines télés refusent l'avance à chaud : on relance à la position
                await send(at: target)
            }
        } else {
            await send(at: target)
        }
    }

    public func skip(_ delta: Double) async { await seek(to: position + delta) }

    public func setVolume(_ v: Int) async {
        volume = max(0, min(100, v))
        try? await renderer?.setVolume(volume ?? 0)
    }

    public func toggleMute() async {
        muted.toggle()
        try? await renderer?.setMute(muted)
    }

    /// Média voisin (épisode suivant : +1 ; chaîne précédente : -1).
    public func step(_ d: Int) async {
        guard let media, let device, let next = neighbour?(media, d) else { return }
        await start(next, on: device)
    }

    /// Reprendre après un échec (même position).
    public func retry() async {
        guard let media, let device else { return }
        var m = media
        m.startAt = position
        await start(m, on: device)
    }

    public func stop() async {
        try? await renderer?.stop()
        await teardown(keepDevice: false)
        phase = .idle
    }

    private func teardown(keepDevice: Bool) async {
        poll?.cancel()
        poll = nil
        server.unpublishAll()
        published = nil
        captionsURL = nil
        plan = nil
        fetched = false
        if !keepDevice { device = nil; media = nil; renderer = nil }
    }

    /// La position affichée peut-elle être changée ? (pas en direct)
    public var canSeek: Bool { plan?.seekable ?? false }
}
