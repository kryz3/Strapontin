import AppKit
import Combine
import StrapontinCore
import StrapontinMedia
import SwiftUI

/// Le cast dans l'app : trouver les télés, envoyer ce qu'on regarde, et la télécommande. Une seule séance à la fois.
@MainActor
final class CastController: ObservableObject {
    static let shared = CastController()

    let session: CastSession
    @Published private(set) var devices: [CastDevice] = []
    @Published private(set) var scanning = false
    /// macOS bloque l'accès au réseau local (le panneau propose d'ouvrir le réglage).
    @Published private(set) var localNetworkBlocked = false
    /// Télés vues sur le réseau (annonce AirPlay) qui ne répondent pas encore : on réessaie toutes les 5 s pendant
    /// 2 min (une Samsung peut mettre longtemps à rouvrir ses services après l'allumage de l'écran).
    @Published private(set) var awaiting: Set<String> = []
    private var awaitTask: Task<Void, Never>?
    /// Télés qui ont répondu pendant la recherche en cours : les autres s'affichent « vérification… », jamais avec
    /// l'état d'une recherche précédente présenté comme actuel.
    @Published private(set) var confirmed: Set<String> = []

    /// Tant que le panneau des télés est ouvert : recherche tout de suite, puis toutes les 8 s.
    func watchWhileOpen() async {
        while !Task.isCancelled {
            await scan()
            try? await Task.sleep(nanoseconds: 8_000_000_000)
        }
    }

    /// Une télé qui vient de répondre : affichée aussitôt (les résultats s'ajoutent au fur et à mesure).
    private func live(_ d: CastDevice) {
        guard !d.standby else { return }
        if let i = devices.firstIndex(where: { $0.id == d.id || (!$0.host.isEmpty && $0.host == d.host) }) {
            var m = devices[i].merged(with: d)
            m.standby = false
            devices[i] = m
            confirmed.insert(m.id)
        } else {
            devices.append(d)
            confirmed.insert(d.id)
        }
    }
    /// Dernière recherche : rien trouvé (dit pourquoi et quoi faire).
    @Published private(set) var scanProblem: String?
    /// Télécommande Samsung de la télé en cours (si l'API répond).
    @Published private(set) var remoteState: SamsungRemote.State = .disconnected
    @Published var remoteOpen = false
    /// La dernière télé choisie (proposée d'emblée par « Regarder sur la télé »).
    @Published private(set) var lastDeviceID: String? = UserDefaults.standard.string(forKey: "castLastDevice")
    /// Une télé en veille qu'on allume avant d'y envoyer la vidéo.
    @Published private(set) var waking: String?

    private var remotes: [String: SamsungRemote] = [:]
    private var activity: NSObjectProtocol?
    private var phaseWatch: AnyCancellable?
    /// Ce qu'on regarde, pour enregistrer la reprise et trouver le suivant.
    private var context: [CastContext] = []
    private var contextIndex = 0
    private var lastSave = Date.distantPast
    private var window: NSWindow?

    struct CastContext {
        var media: CastMedia
        /// Fichier de la bibliothèque, ou clé de reprise IPTV.
        var path: String?
        var progressKey: String?
        var liveEntry: IPTVEntry?
    }

    private init() {
        session = CastSession(pipeline: FFmpegPipeline())
        session.onProgress = { [weak self] m, p, d in self?.saveProgress(p, d) }
        session.neighbour = { [weak self] m, d in self?.neighbour(m, d) }
        phaseWatch = session.$phase.sink { [weak self] p in self?.phaseChanged(p) }
        session.autoAdvance = AppSettings.shared.autoplayNext
        // journal du cast : ~/Library/Logs/Strapontin/cast.log (ordres, états de la télé, requêtes reçues)
        let logURL = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Logs/Strapontin/cast.log")
        try? FileManager.default.createDirectory(at: logURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        let essai = EssaiHarness.enabled
        CastSession.log = { line in
            let text = ISO8601DateFormatter().string(from: Date()) + " " + line + "\n"
            if let h = try? FileHandle(forWritingTo: logURL) { h.seekToEndOfFile(); h.write(Data(text.utf8)); try? h.close() }
            else { try? Data(text.utf8).write(to: logURL) }
            if essai { print("ESSAI cast-journal", line); fflush(stdout) }
        }
        // les télés déjà vues : proposées tout de suite (marquées en veille tant qu'elles n'ont pas répondu)
        if let d = UserDefaults.standard.data(forKey: "castDevices"), let list = try? JSONDecoder().decode([CastDevice].self, from: d) {
            devices = list.map { var x = $0; if x.mac != nil { x.standby = true }; return x }
        }
    }

    private func remember() {
        if let d = try? JSONEncoder().encode(devices) { UserDefaults.standard.set(d, forKey: "castDevices") }
    }

    var lastDevice: CastDevice? { devices.first { $0.id == lastDeviceID } ?? (devices.count == 1 ? devices.first : nil) }

    // MARK: découverte

    var discoverers: [CastDiscoverer] {
        // copie d'essai : la fausse télé, sur la boucle locale (rien n'est envoyé sur le réseau)
        if EssaiHarness.enabled, let t = ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_SSDP"],
           let c = t.lastIndex(of: ":"), let port = UInt16(t[t.index(after: c)...]) {
            return [SSDPDiscoverer(target: (String(t[..<c]), port))]
        }
        return [SSDPDiscoverer(), AirPlayDiscoverer()]
    }

    func scan() async {
        guard !scanning else { return }
        scanning = true
        scanProblem = nil
        confirmed = []
        let box = DeviceBox()
        await withTaskGroup(of: Void.self) { g in
            for d in discoverers {
                g.addTask {
                    await d.scan(timeout: 3) { dev in
                        box.add(dev)
                        Task { @MainActor in CastController.shared.live(dev) }
                    }
                }
            }
        }
        var found = box.all
        // ce que l'API Samsung dit en plus (adresse MAC pour l'allumage)
        for (i, d) in found.enumerated() where d.isSamsung && d.mac == nil {
            if let info = await SamsungRemote.info(host: d.host), let mac = info.mac {
                found[i].mac = mac
                found[i].capabilities.wake = true
            }
        }
        // les télés déjà connues restent proposées (éteintes : on peut tenter de les allumer)
        for old in devices where !found.contains(where: { $0.id == old.id || (!$0.host.isEmpty && $0.host == old.host) || ($0.mac != nil && $0.mac == old.mac) }) && old.mac != nil {
            var o = old; o.standby = true; found.append(o)
        }
        // une télé déjà connue garde son adresse MAC (allumage) même quand seul le DLNA a répondu
        for (i, d) in found.enumerated() where d.mac == nil {
            if let old = devices.first(where: { $0.host == d.host && $0.mac != nil }) { found[i].mac = old.mac; found[i].capabilities.wake = true }
        }
        devices = found.sorted { ($0.standby ? 1 : 0, $0.name) < ($1.standby ? 1 : 0, $1.name) }
        confirmed = Set(devices.filter { !$0.standby }.map(\.id))
        remember()
        if !box.all.contains(where: { !$0.standby }) {
            scanProblem = devices.isEmpty ? CastError.noDeviceFound.localizedDescription
                : "Aucune télé n'a répondu sur le réseau. Allume-la (elle doit être sur le même wifi que le Mac), puis ↻."
            // rien vu : peut-être macOS qui bloque l'accès au réseau local (demande sans réponse, ou refusée)
            if !EssaiHarness.enabled || ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_SSDP"] == nil,
               await LocalNetworkAccess.check() == .denied {
                localNetworkBlocked = true
                scanProblem = CastError.localNetworkDenied.localizedDescription
            }
        } else {
            localNetworkBlocked = false
        }
        scanning = false
        followSleepers()
    }

    /// Les télés annoncées mais pas encore joignables : ressondées toutes seules un moment, avec l'allumage réseau si on
    /// connaît leur vraie adresse MAC, au lieu d'abandonner au premier essai.
    private func followSleepers() {
        let sleepers = devices.filter { $0.standby && !$0.host.isEmpty }.map(\.id)
        awaiting = Set(sleepers)
        guard !sleepers.isEmpty, awaitTask == nil else { return }
        awaitTask = Task { [weak self] in
            let end = Date().addingTimeInterval(120)
            var n = 0
            while Date() < end, let self, !self.awaiting.isEmpty, !Task.isCancelled {
                for d in self.devices where self.awaiting.contains(d.id) { if n % 3 == 0, let mac = d.mac { WakeOnLAN.send(mac: mac) } }
                n += 1
                try? await Task.sleep(nanoseconds: 5_000_000_000)
                await self.scanQuietly()
                self.awaiting = Set(self.devices.filter { $0.standby && !$0.host.isEmpty }.map(\.id))
            }
            self?.awaiting = []
            self?.awaitTask = nil
        }
    }

    /// Une recherche sans relancer le suivi (appelée par lui).
    private func scanQuietly() async {
        let t = awaitTask
        awaitTask = nil
        await scan()
        awaitTask = t
    }

    // MARK: envoyer

    /// Ce que montre le lecteur, envoyé à la télé à la même position ; le lecteur du Mac se ferme (une seule
    /// connexion à l'abonnement IPTV, pas de son en double).
    func castFromPlayer(to device: CastDevice) {
        guard let c = PlayerController.current, c.index < c.queue.count else { return }
        let items = c.queue
        let position = c.model.position
        context = items.map { Self.context(for: $0) }
        contextIndex = c.index
        context[contextIndex].media.startAt = c.isLive ? 0 : position
        c.close()
        // le lecteur du Mac lâche sa connexion au flux avant que la télé n'ouvre la sienne
        let m = context[contextIndex].media
        Task {
            try? await Task.sleep(nanoseconds: 800_000_000)
            self.start(m, on: device)
        }
    }

    func cast(_ media: CastMedia, path: String? = nil, progressKey: String? = nil, to device: CastDevice) {
        context = [CastContext(media: media, path: path, progressKey: progressKey)]
        contextIndex = 0
        start(media, on: device)
    }

    private func start(_ m: CastMedia, on device: CastDevice) {
        // chaque « Envoyer » est noté, même s'il échoue avant d'atteindre la télé
        CastSession.log?("clic Envoyer : « \(m.title) » → \(device.name) (\(device.host.isEmpty ? "adresse inconnue" : device.host))\(device.standby ? ", télé qui ne répond pas encore" : "")")
        lastDeviceID = device.id
        UserDefaults.standard.set(device.id, forKey: "castLastDevice")
        guard device.standby else {
            Task { await session.start(m, on: device) }
            connectRemote(device)
            openRemote()
            return
        }
        // en veille : on l'allume, on attend qu'elle réponde en DLNA, puis on envoie
        openRemote()
        Task {
            guard let awake = await wakeAndWait(device) else {
                CastSession.log?("\(device.name) n'a pas répondu en 40 s : rien envoyé")
                waking = nil
                scanProblem = "\(device.name) ne s'est pas allumée (ou n'accepte pas l'allumage à distance) : allume-la avec sa télécommande, puis réessaie."
                return
            }
            await session.start(m, on: awake)
            connectRemote(awake)
        }
    }

    /// Allume la télé et attend qu'elle réponde (40 s au plus) ; renvoie la télé réveillée, avec son pilotage DLNA.
    func wakeAndWait(_ d: CastDevice) async -> CastDevice? {
        waking = d.name
        defer { waking = nil }
        if let mac = d.mac { WakeOnLAN.send(mac: mac) }
        for i in 0..<8 {
            try? await Task.sleep(nanoseconds: 5_000_000_000)
            if i == 2, let mac = d.mac { WakeOnLAN.send(mac: mac) }   // un paquet peut se perdre
            await scan()
            if let awake = devices.first(where: { !$0.standby && $0.dlna != nil && ($0.host == d.host || $0.mac == d.mac || $0.id == d.id) }) {
                return awake
            }
        }
        return nil
    }

    static func context(for item: PlayItem) -> CastContext {
        var title = item.title
        if let live = item.live { title = live.entry.name }
        let source: CastMedia.Source
        var headers: [String: String] = [:]
        if let live = item.live {
            if !live.userAgent.isEmpty { headers["User-Agent"] = live.userAgent }
            if !live.referer.isEmpty { headers["Referer"] = live.referer }
            source = .live(URL(string: item.path)!, headers: headers)
        } else if item.path.hasPrefix("http"), let u = URL(string: item.path) {
            let p = IPTVStore.shared.playlists.first { URL(string: $0.source)?.host == u.host } ?? IPTVStore.shared.playlists.first
            if let ua = p?.userAgent, !ua.isEmpty { headers["User-Agent"] = ua }
            if let r = p?.referer, !r.isEmpty { headers["Referer"] = r }
            source = .vod(u, headers: headers)
        } else {
            source = .file(URL(fileURLWithPath: item.path))
        }
        var m = CastMedia(source: source, title: title, subtitle: item.subtitle, startAt: item.start)
        if case .file(let f) = source { m.subtitleFile = Self.sidecarSubtitle(for: f) }
        return CastContext(media: m, path: item.live == nil && !item.path.hasPrefix("http") ? item.path : nil,
                           progressKey: item.progressKey, liveEntry: item.live?.entry)
    }

    /// Un .srt à côté du fichier (même nom, ou nom + langue) : proposé à la télé.
    static func sidecarSubtitle(for f: URL) -> URL? {
        let dir = f.deletingLastPathComponent()
        let base = f.deletingPathExtension().lastPathComponent
        let names = (try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? []
        let srt = names.filter { $0.lowercased().hasSuffix(".srt") && $0.hasPrefix(base) }
            .sorted { ($0.lowercased().contains(".fr") ? 0 : 1, $0.count) < ($1.lowercased().contains(".fr") ? 0 : 1, $1.count) }
        return srt.first.map { dir.appendingPathComponent($0) }
    }

    /// Épisode suivant / précédent (file d'attente du lecteur), ou chaîne ± (comme dans le lecteur).
    private func neighbour(_ m: CastMedia, _ d: Int) -> CastMedia? {
        if let cur = context[safe: contextIndex]?.liveEntry {
            let store = IPTVStore.shared
            let list = store.favoriteChannels.contains { $0.id == cur.id } ? store.favoriteChannels
                : store.channels.filter { store.inCountry($0) || $0.id == cur.id }
                    .sorted { ($0.number ?? Int.max, $0.name) < ($1.number ?? Int.max, $1.name) }
            guard !list.isEmpty else { return nil }
            let i = list.firstIndex { $0.id == cur.id } ?? 0
            let e = list[(i + d + list.count) % list.count]
            let p = store.playlist(of: e)
            let v = store.preferredVariant(e)
            let item = PlayItem(path: v?.url ?? e.url, title: e.name, subtitle: e.group, start: 0,
                                live: LiveInfo(entry: e, alternates: [], userAgent: p?.userAgent ?? "", referer: p?.referer ?? ""))
            context[contextIndex] = Self.context(for: item)
            return context[contextIndex].media
        }
        let j = contextIndex + d
        guard context.indices.contains(j) else { return nil }
        contextIndex = j
        var next = context[j].media
        next.startAt = 0
        return next
    }

    var hasNeighbours: (previous: Bool, next: Bool, live: Bool) {
        if context[safe: contextIndex]?.liveEntry != nil { return (true, true, true) }
        return (contextIndex > 0, contextIndex + 1 < context.count, false)
    }

    private func saveProgress(_ p: Double, _ d: Double?) {
        guard let c = context[safe: contextIndex], c.liveEntry == nil, let d, d > 0, p > 0,
              Date().timeIntervalSince(lastSave) > 10 else { return }
        lastSave = Date()
        if let key = c.progressKey {
            if let t = Watch.title(fromStreamKey: key) { Watch.save(t, position: p, duration: d, finished: p > d - 30) }
            else { IPTVStore.shared.saveProgress(key, position: p, duration: d) }
        } else if let path = c.path {
            LibraryStore.shared.saveProgress(path: path, position: p, duration: d, finished: p > d - 30, creditsStart: nil)
            if let f = LibraryStore.shared.files.first(where: { $0.path == path }), let t = Watch.key(of: f) {
                Watch.save(t, position: p, duration: d, finished: p > d - 30, playedPath: path)
            }
        }
    }

    private func phaseChanged(_ p: CastSession.Phase) {
        // le Mac reste éveillé tant que la télé lit ce qu'il envoie
        switch p {
        case .idle, .ended, .failed:
            if let a = activity { ProcessInfo.processInfo.endActivity(a); activity = nil }
        default:
            if activity == nil {
                activity = ProcessInfo.processInfo.beginActivity(options: [.idleSystemSleepDisabled, .userInitiated],
                                                                 reason: "Lecture sur la télé")
            }
        }
    }

    // MARK: télécommande Samsung

    private func connectRemote(_ d: CastDevice) {
        guard d.isSamsung, d.host != "127.0.0.1" || EssaiHarness.enabled else { return }
        if remotes[d.id] == nil {
            let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
                .appendingPathComponent("Strapontin/Cast", isDirectory: true)
            let safe = d.id.replacingOccurrences(of: "[^A-Za-z0-9-]", with: "_", options: .regularExpression)
            let r = SamsungRemote(host: d.host, port: d.samsung?.port ?? 8002, tokenFile: dir.appendingPathComponent("samsung-\(safe).token"))
            r.onState = { s in Task { @MainActor in CastController.shared.remoteState = s } }
            remotes[d.id] = r
        }
    }

    /// Touche de la vraie télécommande (se connecte d'abord ; la télé peut demander « Autoriser »).
    func press(_ key: RemoteKey) {
        guard let d = session.device, let r = remotes[d.id] else { return }
        if r.state == .disconnected || { if case .failed = r.state { return true }; return false }() { r.connect() }
        Task { try? await r.press(key) }
    }

    func wake(_ d: CastDevice) {
        guard let mac = d.mac else { return }
        WakeOnLAN.send(mac: mac)
        Task {
            try? await Task.sleep(nanoseconds: 8_000_000_000)
            await scan()
        }
    }

    // MARK: « Regarder sur la télé » (fiches, épisodes, chaînes)

    /// La prochaine lecture demandée (bouton Lire, chaîne…) part sur cette télé au lieu du lecteur du Mac.
    private var pending: CastDevice?

    /// Lance `play` (le même geste que « Lire ») en l'envoyant sur `device`.
    func playOnTV(_ device: CastDevice, _ play: () -> Void) {
        pending = device
        play()
        // rien n'a été lancé (pas de source) : on n'envoie pas la lecture suivante par surprise
        DispatchQueue.main.asyncAfter(deadline: .now() + 15) { [weak self] in self?.pending = nil }
    }

    /// Appelé par le lecteur : la lecture demandée est pour la télé ?
    func takePending() -> CastDevice? {
        defer { pending = nil }
        return pending
    }

    func castItems(_ items: [PlayItem], to device: CastDevice) {
        guard !items.isEmpty else { return }
        let hadPlayer = PlayerController.current != nil
        PlayerController.current?.close()
        context = items.map { Self.context(for: $0) }
        contextIndex = 0
        let m = context[0].media
        // le lecteur du Mac lâche d'abord sa connexion au flux (abonnements IPTV à une connexion)
        Task {
            if hadPlayer { try? await Task.sleep(nanoseconds: 800_000_000) }
            self.start(m, on: device)
        }
    }

    // MARK: sous-titres en ligne (OpenSubtitles), comme dans le lecteur du Mac

    @Published private(set) var onlineResults: [SubtitleResult] = []
    @Published private(set) var onlineSearching = false
    @Published private(set) var onlineProblem: String?

    /// Le titre en cours, pour chercher ses sous-titres (fichier de la bibliothèque ou film/épisode IPTV).
    private var currentTitleKey: TitleKey? {
        guard let c = context[safe: contextIndex] else { return nil }
        if let p = c.path, let f = LibraryStore.shared.files.first(where: { $0.path == p }) { return Watch.key(of: f) }
        if let k = c.progressKey { return Watch.title(fromStreamKey: k) }
        return nil
    }

    func searchOnlineSubtitles() async {
        onlineSearching = true
        onlineProblem = nil
        defer { onlineSearching = false }
        guard let client = await OpenSubtitlesAccount.shared.client() else {
            onlineProblem = "Recherche en ligne indisponible : pas de clé OpenSubtitles (Réglages › Lecture)."
            return
        }
        let langs = AppSettings.shared.onlineSubLangs.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        do {
            let r: [SubtitleResult]
            if let k = currentTitleKey {
                r = k.kind == .tv
                    ? try await client.search(parentTmdbId: k.tmdbId, season: k.episode?.season, episode: k.episode?.episode, languages: langs)
                    : try await client.search(tmdbId: k.tmdbId, languages: langs)
            } else {
                r = try await client.search(query: session.media?.title, languages: langs)
            }
            onlineResults = Array(OpenSubtitlesClient.rank(r, languages: langs, videoNames: [session.media?.title ?? ""]).prefix(15))
            if onlineResults.isEmpty { onlineProblem = "Aucun sous-titre trouvé en ligne pour ce titre." }
        } catch {
            onlineProblem = "Recherche en ligne impossible : \(error.localizedDescription)"
        }
    }

    func pickOnline(_ r: SubtitleResult) async {
        guard let client = await OpenSubtitlesAccount.shared.client() else { return }
        do {
            let d = try await client.download(fileId: r.id)
            await session.setSubtitles(.downloaded(r.release), data: d.data)
        } catch {
            onlineProblem = "Téléchargement du sous-titre impossible : \(error.localizedDescription)"
        }
    }

    /// Fichiers .srt à côté de la vidéo en cours.
    var sidecarSubtitles: [URL] {
        guard case .file(let f)? = session.media?.source else { return [] }
        let dir = f.deletingLastPathComponent()
        let base = f.deletingPathExtension().lastPathComponent
        return ((try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? [])
            .filter { $0.lowercased().hasSuffix(".srt") && ($0.hasPrefix(base) || $0.lowercased().contains("fr")) }
            .sorted().map { dir.appendingPathComponent($0) }
    }

    /// Épisodes de la file d'attente (pour la liste de la télécommande).
    var episodeList: [(index: Int, title: String, subtitle: String?, current: Bool)] {
        guard context.count > 1, context[safe: contextIndex]?.liveEntry == nil else { return [] }
        return context.enumerated().map { (i, c) in (i, c.media.title, c.media.subtitle, i == contextIndex) }
    }

    func jumpToEpisode(_ i: Int) {
        guard context.indices.contains(i), let d = session.device else { return }
        contextIndex = i
        var m = context[i].media
        m.startAt = 0
        Task { await session.start(m, on: d) }
    }

    // MARK: quitter

    /// Quitter pendant que la télé lit : on prévient, et si on quitte, la télé est arrêtée proprement (position gardée).
    func shouldQuit() -> NSApplication.TerminateReply {
        if EssaiHarness.enabled { print("ESSAI quitter : séance \(session.phase)"); fflush(stdout) }
        guard session.isActive, let d = session.device else { return .terminateNow }
        let a = NSAlert()
        a.messageText = "\(d.name) lit « \(session.media?.title ?? "une vidéo") » envoyée par le Mac."
        a.informativeText = "Quitter Strapontin arrête la lecture sur la télé (la vidéo passe par le Mac). La position est gardée : tu pourras reprendre là où tu en étais."
        a.addButton(withTitle: "Quitter et arrêter la télé")
        a.addButton(withTitle: "Annuler")
        guard EssaiHarness.enabled || a.runModal() == .alertFirstButtonReturn else { return .terminateCancel }
        if let c = context[safe: contextIndex], c.liveEntry == nil, let dur = session.duration {
            lastSave = .distantPast
            saveProgress(session.position, dur)
        }
        // l'ordre « Stop » part tout de suite, sur un fil à part (AppKit, en attente de la réponse, ne fait plus tourner
        // la boucle principale normalement) ; on attend 3 s au plus, puis on quitte quoi qu'il arrive
        let renderer = session.currentRenderer
        let done = DispatchSemaphore(value: 0)
        Task.detached {
            try? await renderer?.stop()
            done.signal()
        }
        _ = done.wait(timeout: .now() + 3)
        if EssaiHarness.enabled { print("ESSAI quitter : télé arrêtée"); fflush(stdout) }
        return .terminateNow
    }

    // MARK: fenêtre de la télécommande

    func openRemote() {
        remoteOpen = true
        if let w = window { w.makeKeyAndOrderFront(nil); return }
        let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 420, height: 560), styleMask: [.titled, .closable, .miniaturizable],
                         backing: .buffered, defer: false)
        w.title = "Télécommande"
        w.isReleasedWhenClosed = false
        let hv = NSHostingView(rootView: CastRemoteView())
        hv.sizingOptions = [.preferredContentSize]
        w.contentView = hv
        w.appearance = NSAppearance(named: .darkAqua)
        w.center()
        w.setFrameAutosaveName("CastRemote")
        w.makeKeyAndOrderFront(nil)
        if EssaiHarness.enabled { EssaiHarness.conceal(w) }
        window = w
    }

    func closeRemote() {
        window?.orderOut(nil)
        remoteOpen = false
    }

    var remoteWindow: NSWindow? { window }
}

private final class DeviceBox: @unchecked Sendable {
    private let lock = NSLock()
    private var list: [CastDevice] = []
    func add(_ d: CastDevice) {
        lock.lock(); defer { lock.unlock() }
        if let i = list.firstIndex(where: { $0.id == d.id || $0.host == d.host }) { list[i] = list[i].merged(with: d) } else { list.append(d) }
    }
    var all: [CastDevice] { lock.lock(); defer { lock.unlock() }; return list }
}

extension Array {
    subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil }
}
