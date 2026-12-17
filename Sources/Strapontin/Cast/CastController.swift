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
    /// Dernière recherche : rien trouvé (dit pourquoi et quoi faire).
    @Published private(set) var scanProblem: String?
    /// Télécommande Samsung de la télé en cours (si l'API répond).
    @Published private(set) var remoteState: SamsungRemote.State = .disconnected
    @Published var remoteOpen = false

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
    }

    // MARK: découverte

    var discoverers: [CastDiscoverer] {
        // copie d'essai : la fausse télé, sur la boucle locale (rien n'est envoyé sur le réseau)
        if EssaiHarness.enabled, let t = ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_SSDP"],
           let c = t.lastIndex(of: ":"), let port = UInt16(t[t.index(after: c)...]) {
            return [SSDPDiscoverer(target: (String(t[..<c]), port))]
        }
        return [SSDPDiscoverer()]
    }

    func scan() async {
        guard !scanning else { return }
        scanning = true
        scanProblem = nil
        let box = DeviceBox()
        await withTaskGroup(of: Void.self) { g in
            for d in discoverers { g.addTask { await d.scan(timeout: 3) { box.add($0) } } }
        }
        var found = box.all
        // ce que l'API Samsung dit en plus (adresse MAC pour l'allumage)
        for (i, d) in found.enumerated() where d.isSamsung && d.mac == nil {
            if let info = await SamsungRemote.info(host: d.host) { found[i].mac = info.mac }
        }
        // les télés déjà connues restent proposées (éteintes : on peut tenter de les allumer)
        for old in devices where !found.contains(where: { $0.id == old.id }) && old.mac != nil { found.append(old) }
        devices = found.sorted { $0.name < $1.name }
        if box.all.isEmpty {
            scanProblem = devices.isEmpty ? CastError.noDeviceFound.localizedDescription
                : "Aucune télé n'a répondu. Si elle est en veille, essaie « Allumer »."
        }
        scanning = false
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
        Task { await session.start(m, on: device) }
        connectRemote(device)
        openRemote()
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
