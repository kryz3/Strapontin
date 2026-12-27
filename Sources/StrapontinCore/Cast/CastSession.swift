import Combine
import Foundation

/// La séance de cast en cours (une seule à la fois) : ce que la télé lit, son état réel lu sur elle, et les commandes.
/// La télécommande de l'app ne parle qu'à elle.
///
/// Vérité du lien : rien n'est supposé. L'état vient de la télé (interrogée chaque seconde) et du serveur du Mac (les
/// octets qu'elle tire vraiment). Une pause, un arrêt ou un changement de source faits sur la télé elle-même se voient
/// à la seconde suivante ; « Lecture » n'est affiché que si la télé le dit et reçoit bien la vidéo.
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
    /// Débit réellement tiré par la télé (octets/s, moyenne sur quelques secondes) ; nil avant le premier octet.
    @Published public private(set) var throughput: Double?
    /// Pistes du fichier (son, sous-titres), lues après l'envoi ; vides pour une chaîne en direct.
    @Published public private(set) var tracks: [MediaTrack] = []
    public enum SubtitleChoice: Equatable { case none, embedded(Int), file(URL), downloaded(String) }
    @Published public private(set) var subtitleChoice: SubtitleChoice = .none
    /// Décalage appliqué aux sous-titres envoyés (secondes, + = plus tard).
    @Published public private(set) var subtitleShift: Double = 0
    /// Sous-titres en image en cours de conversion en texte (0…1), nil sinon.
    @Published public private(set) var subtitleWork: Double?
    private var subtitleData: Data?
    /// Message passager (« Commande refusée par la télé : … ») : aucun bouton ne doit échouer en silence.
    @Published public private(set) var notice: String?

    public let server: CastServer
    let pipeline: MediaPipeline?
    let makeRenderer: @Sendable (CastDevice) -> CastRenderer?
    private var renderer: CastRenderer?
    private var published: URL?
    private var captionsURL: URL?
    /// En conversion : la position de départ du flux en cours (la télé compte depuis 0).
    private var offset: Double = 0
    /// Position demandée au dernier envoi : tant que la télé charge (position lue à 0), c'est là qu'on en est vraiment.
    private var lastSendStart: Double = 0
    /// Où reprendre lors d'un renvoi (sous-titres, piste son, nouvelle adresse) : la position lue, ou celle demandée si
    /// la télé n'a pas encore démarré (26/12 : piste son changée pendant le chargement → film reparti de zéro).
    private var resumePoint: Double {
        if media?.isLive == true { return 0 }
        return sawPlaying ? position : max(position, pendingSeek ?? lastSendStart)
    }
    private var poll: Task<Void, Never>?
    private var failures = 0
    private var startedAt = Date()
    /// Chaque lancement a son numéro : un lancement plus récent annule ce que fait l'ancien (deux casts coup sur coup).
    private var generation = 0
    private var seekTask: Task<Void, Never>?
    private var starting = false
    /// La télé a dit « lecture » pour ce qui est en cours : avant ça, un « arrêté » veut dire « en chargement ».
    private var sawPlaying = false
    /// Envois en cours (ordres à la télé pas encore tous passés) : l'état qu'elle donne alors est celui de l'ancienne
    /// vidéo, sur lequel il ne faut rien décider (ni la retirer, ni lui redonner « lecture »).
    private var sending = 0
    /// Position de reprise à demander une fois que la télé lit vraiment (une avance pendant le chargement la perd).
    private var pendingSeek: Double?
    private var lastState: RendererStatus.State?
    private var lastReplay = Date.distantPast
    /// Juste après une avance, une Samsung peut passer un instant par « arrêté » : ce n'est pas un arrêt.
    private var graceUntil = Date.distantPast
    /// La télé a annoncé lire notre adresse au moins une fois (avant, une autre adresse n'est pas « une autre source »).
    private var seenOurURI = false
    /// Dernière relance automatique d'un flux que la télé ne tirait plus.
    private var lastRevive = Date.distantPast
    /// Vidéos remplacées mais peut-être encore lues par la télé (elle n'a pas obéi au « Stop ») : retirées seulement quand
    /// elle a pris la nouvelle, ou au bout de 30 s. Jamais une vidéo retirée sous les yeux de la télé.
    private var retiring: [(url: URL, since: Date)] = []

    /// Retire les anciennes vidéos que la télé ne lit plus : elle en a pris une autre, ou elle est arrêtée.
    private func retireOld(tvURI: String?, tvState: RendererStatus.State?) {
        let keep = retiring.filter { r in
            let token = r.url.pathComponents.dropLast().last ?? ""
            let stillThere = tvURI.map { $0.contains(token) } ?? true
            let idle = tvState == .stopped || tvState == .noMedia
            // en lecture de l'ancienne vidéo : gardée (au plus 10 min, si la télé ne répond plus du tout)
            return stillThere && !idle && Date().timeIntervalSince(r.since) < 600
        }
        for r in retiring where !keep.contains(where: { $0.url == r.url }) { server.unpublish(r.url) }
        retiring = keep
    }
    /// Journal du cast (ordres, états lus sur la télé, requêtes reçues), pour comprendre un échec chez soi.
    nonisolated(unsafe) public static var log: (@Sendable (String) -> Void)?
    func note(_ s: String) { Self.log?(s); onNote?(s) }
    /// Journal de cette séance seule (essais : plusieurs séances à la fois).
    public var onNote: ((String) -> Void)?
    private var lastTraffic: (bytes: Int64, at: Date)?
    private var noticeTask: Task<Void, Never>?
    /// L'adresse du Mac quand on a publié la vidéo (si elle change, les adresses données à la télé sont mortes).
    private var servedFrom: String?
    /// Délai pour que la télé vienne chercher la vidéo, avant de dire qu'elle ne vient pas (pare-feu, autre réseau).
    var fetchDeadline: TimeInterval = 15
    /// Sans un octet tiré pendant ce temps alors que la télé dit « lecture » : on ne l'affiche plus comme telle.
    var starvedAfter: TimeInterval = 12
    /// Enchaîner l'épisode suivant à la fin (comme le lecteur du Mac).
    public var autoAdvance = true
    /// Prévenu à chaque seconde (pour enregistrer la position de reprise).
    public var onProgress: ((CastMedia, Double, Double?) -> Void)?
    /// Média suivant / précédent (épisode suivant, chaîne ±), fourni par l'app.
    public var neighbour: ((CastMedia, Int) -> CastMedia?)?
    /// L'adresse du Mac vers une télé (remplaçable pour les essais).
    var localAddress: (String) -> String? = LocalAddress.toward

    public init(server: CastServer = CastServer(), pipeline: MediaPipeline?,
                makeRenderer: @escaping @Sendable (CastDevice) -> CastRenderer? = { d in
                    d.dlna.map { DLNAControl($0, samsung: d.isSamsung) }
                }) {
        self.server = server
        self.pipeline = pipeline
        self.makeRenderer = makeRenderer
        server.onEvent = { [weak self] e in
            switch e {
            case .fetched(let path, let from, let method, let range):
                let name = path.split(separator: "/").last.map(String.init) ?? path
                Self.log?("télé \(from) → \(method) \(name)\(range.map { " Range: \($0)" } ?? "")")
                if method == "GET" { Task { @MainActor in self?.fetched = true } }
            case .refused(let from):
                Self.log?("requête refusée (adresse \(from) ≠ télé)")
            }
        }
    }

    public var isActive: Bool {
        switch phase { case .idle, .ended, .failed: return false; default: return true }
    }

    // MARK: lancer

    /// Envoie `media` à `device` (remplace ce qui passait ; si c'était sur une autre télé, elle est arrêtée).
    public func start(_ media: CastMedia, on device: CastDevice) async {
        generation += 1
        let gen = generation
        // un lancement à la fois : le précédent finit de parler à la télé avant que celui-ci ne commence (sinon son
        // ordre pourrait arriver après le nôtre, et la télé lirait une adresse déjà retirée)
        while starting { try? await Task.sleep(nanoseconds: 20_000_000) }
        guard gen == generation else { return }
        starting = true
        defer { starting = false }
        if let old = self.device, old.id != device.id, let r = renderer { try? await r.stop() }
        // même télé (épisode suivant, chaîne ±, « Réessayer ») : on l'arrête d'abord et on attend qu'elle le soit, avant de
        // retirer la vidéo qu'elle lit (sinon elle la perd en pleine lecture)
        else if let r = renderer, published != nil || !retiring.isEmpty, isActive || phase == .reconnecting || {
                    if case .failed = phase { return true }; return false }() {
            poll?.cancel()
            // la vidéo en cours reste servie jusqu'à ce que la télé la lâche (elle peut encore la redemander)
            if let p = published, self.media?.isLive != true { retiring.append((p, Date())) }
            published = nil
            note("même télé : arrêt avant d'envoyer la suite (génération \(gen))")
            _ = try? await Self.whenReady(tries: 3) { try await r.stop() }
            for _ in 0..<10 {
                if let st = try? await r.status(), st.state == .stopped || st.state == .noMedia { break }
                try? await Task.sleep(nanoseconds: 500_000_000)
            }
        }
        guard gen == generation else { return }
        await teardown(keepDevice: true)
        self.device = device
        self.media = media
        self.position = media.startAt
        self.duration = media.format?.duration
        self.throughput = nil
        guard let r = makeRenderer(device) else { fail(.notSupported("recevoir une vidéo")); return }
        renderer = r
        do {
            try server.start()
        } catch {
            fail(.localNetworkDenied); return
        }
        server.allowedHost = device.host
        servedFrom = localAddress(device.host)
        server.hostAddress = servedFrom ?? "127.0.0.1"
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
                guard gen == generation else { return }
                if case .file = m.source { fail(.sourceFailed(error.localizedDescription)); return }
                // flux : on le relaiera tel quel, la télé dira si elle le lit
            }
            guard gen == generation else { return }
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
        subtitleShift = 0
        subtitleChoice = .none
        subtitleData = nil
        if let sub = m.subtitleFile, device.capabilities.subtitles != .none, let data = try? Data(contentsOf: sub) {
            subtitleData = data
            subtitleChoice = .file(sub)
            captionsURL = server.publish(.data(data, mime: "text/srt"), name: "sous-titres.srt")
        }
        tracks = []
        if !m.isLive, let pipeline {
            let src = m.source
            Task { [weak self] in
                let t = (try? await pipeline.tracks(src)) ?? []
                guard let self, gen == self.generation else { return }
                self.tracks = t
            }
        }
        await send(at: m.startAt, generation: gen)
    }

    /// Publie la vidéo (depuis `start` secondes s'il faut la convertir) et la donne à la télé.
    private func send(at start: Double, generation gen: Int? = nil) async {
        let gen = gen ?? generation
        guard gen == generation, let media, let plan, let device, let renderer else { return }
        sending += 1
        defer { sending -= 1 }
        poll?.cancel()
        // un état lu juste avant (encore en route) ne doit pas être pris pour celui de la nouvelle vidéo : notre propre
        // « Stop » serait vu comme un arrêt fait sur la télé
        let previous = published
        published = nil
        // la télé lit déjà une vidéo à nous : on l'arrête d'abord, et on attend qu'elle le soit (sinon le nouvel ordre
        // arrive pendant qu'elle change de vidéo, et elle répond « pas maintenant »)
        if previous != nil, sawPlaying || lastState == .transitioning || lastState == .paused {
            note("arrêt de la vidéo en cours avant d'envoyer la suivante")
            _ = try? await renderer.stop()
            for _ in 0..<10 {
                if let st = try? await renderer.status(), st.state == .stopped || st.state == .noMedia { break }
                try? await Task.sleep(nanoseconds: 500_000_000)
            }
            guard gen == generation else { return }
        }
        if let previous {
            // un flux IPTV : retiré tout de suite (une seule connexion chez le fournisseur) ; un fichier : gardé un moment,
            // au cas où la télé le lirait encore
            if case .live = media.source { server.unpublish(previous) } else { retiring.append((previous, Date())) }
        }
        fetched = false
        lastTraffic = nil
        lastSendStart = start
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
        case .convert(let audio, let video):
            guard let pipeline else { return }
            let source = media.source
            let idx = media.format?.audioIndex
            let from = media.isLive ? 0 : start
            url = server.publish(.stream(mime: plan.mime, exclusive: true, captions: captionsURL) { sink, _ in
                try await pipeline.convert(source, start: from, audio: audio, video: video, audioIndex: idx, into: sink)
            }, name: name)
            offset = from
        }
        published = url
        note("envoi à \(device.name) (\(device.host)) : \(plan.reason), \(plan.mime)\(start > 1 ? ", à \(Int(start)) s" : "")")
        do {
            let cap = captionsURL, art = media.artwork, dur = media.format?.duration, title = media.title
            let current: @MainActor () -> Bool = { [weak self] in self?.generation == gen }
            try await Self.whenReady(still: current) {
                try await renderer.load(url, mime: plan.mime, title: title, duration: dur, captions: cap, artwork: art, byteSeek: plan.byteSeek)
            }
            guard gen == generation else { return }
            try await Self.whenReady(still: current) { try await renderer.play() }
        } catch let f as UPnPFault where f.code == 714 && plan.route == .serveFile && pipeline != nil {
            // la télé refuse ce type de fichier : on le lui recoupe en MPEG-TS, ce qu'elles lisent toutes
            let audio: CastPlan.AudioAction = media.format?.audioCodec == nil ? .none : .copy
            self.plan = CastPlan(route: .convert(audio: audio, video: .copy), mime: "video/mpeg", byteSeek: false, seekable: true,
                                 reason: "la télé refuse le \(media.format?.container ?? "fichier") : recoupé en MPEG-TS")
            await send(at: start, generation: gen)
            return
        } catch {
            guard gen == generation else { return }
            fail(map(error)); return
        }
        guard gen == generation else { return }
        // fichier servi tel quel : la position de reprise est demandée quand la télé lit vraiment. Un renvoi en cours de
        // lecture (sous-titres, piste son) reprend même à quelques secondes (vu sur la QLED : la mire repartait de zéro).
        pendingSeek = plan.byteSeek && start > (previous == nil ? 30 : 3) ? start : nil
        sawPlaying = false
        seenOurURI = false
        lastState = nil
        startedAt = Date()
        failures = 0
        phase = .buffering
        startPolling()
    }

    /// Un ordre que la télé refuse « pas maintenant » (UPnP 701 : elle change de vidéo, elle charge) est réessayé
    /// pendant quelques secondes au lieu d'être pris pour un refus.
    /// `still` : la séance qui a donné l'ordre est-elle toujours la séance en cours ? Vérifié avant chaque essai : après
    /// un arrêt voulu, « Réessayer » ou un autre envoi, un ordre réessayé ne doit plus partir (26/12 : un Play refusé
    /// « pas maintenant », réessayé après le Stop, relançait une vidéo déjà retirée → 404 ; CastChaosTests).
    static func whenReady(tries: Int = 10, still: @MainActor () -> Bool = { true }, _ op: () async throws -> Void) async throws {
        var n = 0
        while true {
            guard await still() else { throw CancellationError() }
            do { try await op(); return } catch let f as UPnPFault where f.kind == .notNow && n < tries {
                n += 1
                CastSession.log?("la télé répond « pas maintenant » (\(f.code)) : nouvel essai dans 1 s")
                try await Task.sleep(nanoseconds: 1_000_000_000)
            } catch let e as URLError where n < min(tries, 3) && [.networkConnectionLost, .timedOut, .cannotParseResponse, .badServerResponse].contains(e.code) {
                // ordre perdu en route (Wi-Fi) : on le renvoie
                n += 1
                CastSession.log?("ordre perdu en route (\(NetworkReason.describe(e))) : renvoi")
                try await Task.sleep(nanoseconds: 500_000_000)
            }
        }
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

    /// Interroge la télé et le serveur ; l'affichage suit ce qu'ils disent, rien d'autre.
    func refresh() async {
        guard let renderer, let device, let published else { return }
        let gen = generation
        let s: RendererStatus
        do {
            s = try await renderer.status()
        } catch {
            guard gen == generation else { return }
            failures += 1
            if failures >= 3, isActive { phase = .reconnecting }
            if failures >= 30 { fail(.deviceUnreachable(device.name)) }
            return
        }
        guard gen == generation, self.published == published else { return }
        // un envoi est en route : la télé n'a peut-être pas encore pris la nouvelle vidéo. Son état (« arrêtée » sur
        // l'ancienne) ne dit rien de la nouvelle : sur cet état, l'ancienne vidéo était retirée puis relancée par un
        // ordre « lecture » → 404 (CastChaosTests en intégration, 24 et 26/12 ; reproduit par
        // testNoStaleReplayWhileTheTVStillHoldsTheOldVideo)
        if sending > 0 {
            if let v = s.volume { volume = v }
            if let m = s.muted { muted = m }
            return
        }
        retireOld(tvURI: s.currentURI, tvState: s.state)
        if s.state != lastState {
            note("état de la télé : \(s.state.rawValue)\(s.position.map { " à \(Int($0)) s" } ?? "")")
            lastState = s.state
        }
        let wasReconnecting = phase == .reconnecting
        failures = 0
        if let v = s.volume { volume = v }
        if let m = s.muted { muted = m }

        // la télé lit-elle encore notre vidéo ? (une autre app, une autre source, un autre téléphone l'a prise)
        let token = published.pathComponents.dropLast().last ?? ""
        // un ordre « lecture » ne part que si la télé tient bien notre vidéo actuelle (sinon elle relancerait une autre)
        let tvOnOurs = s.currentURI.map { $0.isEmpty || token.isEmpty || $0.contains(token) } ?? true
        if let uri = s.currentURI, !uri.isEmpty, !token.isEmpty {
            if uri.contains(token) { seenOurURI = true }
            // une autre adresse après avoir lu la nôtre : quelqu'un a pris la télé (pas : elle n'a pas encore pris la nôtre)
            else if seenOurURI, !uri.contains("/cast/"), fetched || wasReconnecting { fail(.tvSwitched(device.name)); return }
        }

        // ce que la télé tire vraiment
        let t = server.traffic(for: published)
        if let last = lastTraffic, t.bytes > last.bytes {
            let rate = Double(t.bytes - last.bytes) / max(0.5, Date().timeIntervalSince(last.at))
            throughput = throughput.map { $0 * 0.6 + rate * 0.4 } ?? rate
        } else if let last = lastTraffic, Date().timeIntervalSince(last.at) > 3 {
            throughput = 0
        }
        if lastTraffic == nil || t.bytes != lastTraffic?.bytes { lastTraffic = (t.bytes, Date()) }
        let starving = plan?.byteSeek == false && fetched && (t.last.map { Date().timeIntervalSince($0) > starvedAfter } ?? true)

        // la position : seulement quand la télé a une vidéo en cours (arrêtée, elle répond 0:00:00)
        if [.playing, .paused, .transitioning].contains(s.state), let p = s.position { position = offset + p }
        if plan?.byteSeek == true, let d = s.duration, d > 0 { duration = d }

        let elapsed = Date().timeIntervalSince(startedAt)
        switch s.state {
        case .playing:
            // la télé dit « lecture » mais ne tire plus rien depuis un moment (flux) : on dit ce qui est vrai
            phase = starving ? .buffering : .playing
            // et si ça dure, on lui redonne le flux à la position actuelle (une télé bloquée ne se débloque pas seule)
            if starving, let last = t.last ?? lastTraffic?.at, Date().timeIntervalSince(last) > starvedAfter * 2,
               Date().timeIntervalSince(lastRevive) > 45, media?.isLive != true || plan?.route == .relay {
                lastRevive = Date()
                note("la télé dit « lecture » mais ne tire plus rien depuis \(Int(Date().timeIntervalSince(last))) s : flux renvoyé à \(Int(position)) s")
                await send(at: media?.isLive == true ? 0 : position)
                return
            }
            if !sawPlaying {
                sawPlaying = true
                if let t = pendingSeek {
                    pendingSeek = nil
                    note("reprise : avance à \(Int(t)) s")
                    graceUntil = Date().addingTimeInterval(12)
                    do { try await Self.whenReady { try await renderer.seek(to: t) } } catch {
                        await seekRefused(at: t)
                    }
                }
            }
        case .paused:
            phase = .paused
        case .transitioning:
            phase = .buffering
            // en transition depuis trop longtemps sans avoir lu : un nouvel ordre « lecture » la débloque souvent
            // (la QLED Q80C met ~30 s à charger un gros MKV et refuse tout ordre pendant ce temps : on la laisse faire)
            if !sawPlaying, elapsed > 40, Date().timeIntervalSince(lastReplay) > 10 {
                lastReplay = Date()
                note("toujours en chargement après \(Int(elapsed)) s : nouvel ordre « lecture »")
                if tvOnOurs { try? await renderer.play() }
            }
        case .stopped, .noMedia:
            if let d = duration, d > 0, position > d - 20 {
                finished()
            } else if !fetched, elapsed > fetchDeadline {
                fail(.neverFetched(device.name))
            } else if sawPlaying, Date() < graceUntil {
                // juste après une avance : la télé recharge
                phase = .buffering
                if Date().timeIntervalSince(lastReplay) > 4 {
                    lastReplay = Date()
                    note("arrêt passager après une avance : nouvel ordre « lecture »")
                    if tvOnOurs { try? await renderer.play() }
                }
            } else if sawPlaying, elapsed > 4 {
                // arrêtée sur la télé (touche Stop, Retour, veille) : on le dit, et « Reprendre » repart d'ici
                fail(.stoppedOnTV(device.name))
            } else if !sawPlaying, elapsed > 40 {
                fail(.formatRefused(device.name, detail: fetched ? "elle a chargé la vidéo mais n'a pas démarré la lecture"
                                                              : "elle s'est arrêtée sans lire"))
            } else if !sawPlaying {
                // encore en chargement : certaines Samsung attendent un nouvel ordre « lecture » une fois prêtes
                phase = .buffering
                if Date().timeIntervalSince(lastReplay) > 5, elapsed > 3 {
                    lastReplay = Date()
                    note("la télé est à l'arrêt sans avoir lu : nouvel ordre « lecture »")
                    if tvOnOurs { try? await renderer.play() }
                }
            }
        case .unknown:
            break
        }
        if case .buffering = phase, !fetched, elapsed > fetchDeadline {
            fail(.neverFetched(device.name))
        }
        if let media { onProgress?(media, position, duration) }
    }

    /// Fin de la vidéo : épisode suivant enchaîné s'il y en a un, sinon « Terminé ».
    private func finished() {
        poll?.cancel()
        if autoAdvance, let media, !media.isLive, let next = neighbour?(media, 1), let device {
            Task { await start(next, on: device) }
            return
        }
        phase = .ended
    }

    private func map(_ error: Error) -> CastError {
        let name = device?.name ?? "La télé"
        if let f = error as? UPnPFault {
            // « refuse la vidéo » seulement quand c'est prouvé (type ou format refusé) ; le reste est dit tel quel
            switch f.kind {
            case .videoRefused: return .formatRefused(name, detail: f.meaning)
            case .unreachableURL: return .neverFetched(name)
            case .notNow: return .tvBusy(name, detail: f.meaning)
            case .seekRefused, .other: return .tvBusy(name, detail: f.meaning)
            }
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
        note("échec : \(e.localizedDescription)")
        phase = .failed(e)
        poll?.cancel()
        // la télé est partie : la conversion ou le relais s'arrête (et la connexion IPTV se libère). Sinon la vidéo reste
        // servie : la télé peut encore la lire (un ordre a échoué, pas la lecture) ; « Réessayer » ou « Arrêter » la retire.
        if case .deviceUnreachable = e, let published { server.unpublish(published) }
    }

    private func say(_ text: String) {
        notice = text
        noticeTask?.cancel()
        noticeTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 6_000_000_000)
            if !Task.isCancelled { self?.notice = nil }
        }
    }

    /// Une commande refusée par la télé est dite (jamais un bouton qui ne fait rien en silence).
    private func command(_ what: String, _ op: () async throws -> Void) async -> Bool {
        do { try await op(); return true } catch {
            if let f = error as? UPnPFault { say("\(what) refusé par la télé : \(f.meaning).") }
            else { say("\(what) : la télé ne répond pas.") }
            return false
        }
    }

    // MARK: commandes

    public func togglePause() async {
        guard let renderer else { return }
        switch phase {
        case .playing, .buffering:
            if await command("Pause", { try await renderer.pause() }) { phase = .paused }
        case .paused:
            graceUntil = Date().addingTimeInterval(12)   // une Samsung peut repasser par « arrêtée » en reprenant
            note("reprise demandée : ordre « lecture »")
            if await command("Lecture", { try await renderer.play() }) { phase = .buffering }
        case .failed, .ended:
            await retry()
        default:
            break
        }
        await refresh()
    }

    /// Aller à `t` secondes : la télé avance d'elle-même (fichier servi), sinon on relance la conversion à `t`.
    /// Des appuis rapides n'empilent ni conversions ni connexions : seule la dernière position est envoyée.
    public func seek(to t: Double) async {
        guard let plan, plan.seekable, let renderer else {
            if media?.isLive == true { say("Pas d'avance en direct.") }
            return
        }
        let target = max(0, duration.map { min(t, $0 - 2) } ?? t)
        position = target
        seekTask?.cancel()
        if plan.byteSeek {
            seekTask = Task { [weak self] in
                try? await Task.sleep(nanoseconds: 250_000_000)
                guard !Task.isCancelled, let self else { return }
                self.graceUntil = Date().addingTimeInterval(12)
                self.note("avance à \(Int(target)) s")
                let gen = self.generation
                do { try await Self.whenReady(still: { [weak self] in self?.generation == gen }) { try await renderer.seek(to: target) } } catch {
                    guard gen == self.generation, !(error is CancellationError) else { return }
                    await self.seekRefused(at: target)
                }
            }
        } else {
            seekTask = Task { [weak self] in
                try? await Task.sleep(nanoseconds: 600_000_000)
                guard !Task.isCancelled, let self else { return }
                await self.send(at: target)
            }
        }
        await seekTask?.value
    }

    /// La télé refuse d'avancer dans le fichier (certaines Samsung, selon le fichier) : on le lui renvoie recoupé en
    /// MPEG-TS à partir de la bonne position (image et son recopiés), ce qui marche partout.
    private func seekRefused(at target: Double) async {
        guard let plan, pipeline != nil, case .serveFile = plan.route else { return }
        note("la télé refuse l'avance dans ce fichier : envoi recoupé en MPEG-TS à partir de \(Int(target)) s")
        let audio: CastPlan.AudioAction = media?.format?.audioCodec == nil ? .none : .copy
        self.plan = CastPlan(route: .convert(audio: audio, video: .copy), mime: "video/mpeg", byteSeek: false, seekable: true,
                             reason: "avance faite par le Mac (la télé ne sait pas avancer dans ce fichier)")
        await send(at: target)
    }

    public func skip(_ delta: Double) async { await seek(to: position + delta) }

    // MARK: sous-titres et son

    /// Ce que la télé sait faire des sous-titres (sinon, dit pourquoi).
    public var subtitlesUnavailable: String? {
        guard let device else { return "aucune télé" }
        if device.capabilities.subtitles == .none { return "cette télé ne reçoit pas de sous-titres séparés" }
        if media?.isLive == true { return "pas de sous-titres pour une chaîne en direct" }
        return nil
    }

    /// Choisit les sous-titres envoyés à la télé (ou aucun) ; la télé les reçoit avec la vidéo, qui repart à la même position.
    public func setSubtitles(_ choice: SubtitleChoice, data: Data? = nil) async {
        guard subtitlesUnavailable == nil, let media else { return }
        var srt: Data?
        switch choice {
        case .none: srt = nil
        case .file(let u): srt = try? Data(contentsOf: u)
        case .downloaded: srt = data
        case .embedded(let i):
            guard let pipeline else { return }
            let track = tracks.first { $0.index == i }
            do {
                if let track, !track.isText {
                    // image (PGS des Blu-ray, VobSub) : changée en texte sur le Mac, puis envoyée
                    subtitleWork = 0
                    note("sous-titres en image (piste \(i), \(track.codec)) : conversion en texte")
                    srt = try await pipeline.imageSubtitleSRT(media.source, index: i, language: track.language) { [weak self] p in
                        Task { @MainActor in if self?.subtitleWork != nil { self?.subtitleWork = p } }
                    }
                    subtitleWork = nil
                    guard self.media?.source == media.source else { return }   // autre vidéo entre-temps
                } else {
                    srt = try await pipeline.subtitleSRT(media.source, index: i)
                }
            } catch {
                subtitleWork = nil
                note("sous-titres de la piste \(i) impossibles : \(error.localizedDescription)")
                say("Sous-titres impossibles à envoyer : \(error.localizedDescription)"); return
            }
        }
        if choice != .none, (srt?.isEmpty ?? true) { say("Ces sous-titres sont vides."); return }
        subtitleChoice = choice
        subtitleData = srt
        subtitleShift = 0
        await resendCaptions()
    }

    /// Décale les sous-titres (Z / X sur le Mac) et les renvoie.
    public func shiftSubtitles(by delta: Double) async {
        guard subtitleData != nil else { return }
        subtitleShift += delta
        await resendCaptions()
    }

    private func resendCaptions() async {
        if let c = captionsURL { server.unpublish(c); captionsURL = nil }
        if let d = subtitleData {
            let shifted = subtitleShift == 0 ? d : SRT.shift(d, by: subtitleShift)
            captionsURL = server.publish(.data(shifted, mime: "text/srt"), name: "sous-titres.srt")
        }
        note("sous-titres : \(subtitleData == nil ? "aucun" : "envoyés")\(subtitleShift == 0 ? "" : String(format: ", décalés de %+.1f s", subtitleShift))")
        // la télé lit les sous-titres annoncés avec la vidéo : on la lui redonne, à la même position
        await send(at: resumePoint)
    }

    /// Piste son : la télé ne sait pas changer de piste par DLNA ; le Mac lui envoie la vidéo avec la piste choisie.
    public func setAudioTrack(_ index: Int) async {
        guard var m = media, let plan, !m.isLive, pipeline != nil else { return }
        guard var f = m.format else { return }
        f.audioIndex = index
        f.audioCodec = tracks.first { $0.index == index }?.codec ?? f.audioCodec
        m.format = f
        media = m
        let track = tracks.first { $0.index == index }
        let needs = track.map { !(device?.capabilities.audioCodecs.contains($0.codec) ?? true) } ?? false
        let audio: CastPlan.AudioAction = needs ? .toAC3 : .copy
        let video: CastPlan.VideoAction = { if case .convert(_, let v) = plan.route { return v }; return .copy }()
        self.plan = CastPlan(route: .convert(audio: audio, video: video), mime: "video/mpeg", byteSeek: false, seekable: true,
                             reason: "son : \(track?.label ?? "piste \(index)")")
        note("piste son choisie : \(track?.label ?? "\(index)")")
        await send(at: resumePoint)
    }

    private var volumeTask: Task<Void, Never>?

    /// Le curseur peut appeler très souvent : seule la dernière valeur part, au plus tous les 300 ms.
    public func setVolume(_ v: Int) async {
        let target = max(0, min(100, v))
        volume = target
        guard let renderer else { return }
        volumeTask?.cancel()
        volumeTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 300_000_000)
            guard !Task.isCancelled, let self else { return }
            _ = await self.command("Volume", { try await renderer.setVolume(target) })
        }
        await volumeTask?.value
    }

    public func toggleMute() async {
        guard let renderer else { return }
        let target = !muted
        if await command("Son", { try await renderer.setMute(target) }) { muted = target }
    }

    /// Média voisin (épisode suivant : +1 ; chaîne précédente : -1).
    public func step(_ d: Int) async {
        guard let media, let device else { return }
        guard let next = neighbour?(media, d) else {
            say(media.isLive ? "Pas d'autre chaîne." : d > 0 ? "Pas d'épisode suivant." : "Pas d'épisode précédent.")
            return
        }
        await start(next, on: device)
    }

    /// Reprendre après un échec ou un arrêt (même position).
    public func retry() async {
        guard let media, let device else { return }
        var m = media
        m.startAt = m.isLive ? 0 : position
        await start(m, on: device)
    }

    /// L'adresse du Mac a changé (autre réseau, nouvelle IP) : les adresses données à la télé ne mènent plus nulle
    /// part ; on la lui redonne, à la position actuelle.
    public func networkChanged() async {
        guard let device, isActive || phase == .reconnecting else { return }
        let now = localAddress(device.host)
        guard now != servedFrom else { return }
        servedFrom = now
        server.hostAddress = now ?? "127.0.0.1"
        guard now != nil else { phase = .reconnecting; return }
        await send(at: resumePoint)
    }

    public func stop() async {
        generation += 1
        note("arrêt demandé (génération \(generation))")
        if let renderer { _ = try? await renderer.stop() }
        await teardown(keepDevice: false)
        phase = .idle
    }

    private func teardown(keepDevice: Bool) async {
        // même télé (épisode suivant, avance recoupée, « Réessayer ») : la vidéo d'avant reste servie jusqu'à ce que la
        // télé la lâche. Un ordre « Stop » perdu, ou un envoi encore en route, la laissait sinon charger une adresse déjà
        // retirée (404 en plein chargement : vu par les séances automatiques en intégration, 24/12). Un flux en direct
        // est retiré tout de suite (une seule connexion chez le fournisseur).
        var keep: [URL] = []
        if keepDevice, media?.isLive != true { keep = retiring.map(\.url) + [published].compactMap { $0 } }
        retiring = keep.map { ($0, Date()) }
        poll?.cancel()
        poll = nil
        seekTask?.cancel()
        server.unpublishAll(except: keep)
        published = nil
        captionsURL = nil
        plan = nil
        fetched = false
        throughput = nil
        if !keepDevice { device = nil; media = nil; renderer = nil }
    }

    /// Le pilote de la télé en cours (pour l'arrêter en quittant l'app, hors de la boucle principale).
    public var currentRenderer: CastRenderer? { renderer }

    /// La position affichée peut-elle être changée ? (pas en direct)
    public var canSeek: Bool { plan?.seekable ?? false }
}
