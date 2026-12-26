import AppKit
import StrapontinCore
import SwiftUI

/// Pilotage d'une copie d'essai isolée (captures d'écran sans droit d'enregistrement de l'écran, sans prendre la main
/// sur le Mac). Inerte tant que la variable d'environnement STRAPONTIN_ESSAI n'est pas définie : la vraie app ne l'a jamais.
///
/// Commandes (notification distribuée « io.github.kryz3.strapontin.essai.cmd », objet = texte) :
///   tab:home|movies|shows|discover · open:<valeur de navigation> · back · search:<texte>
///   snap:<chemin.png> · add-file:<chemin.torrent> · add-magnet:<lien>
///   assign:<id entrée>|movie|<tmdb> · attach:<empreinte>|movie|<tmdb> · cancel:<empreinte> · delete-item:<id entrée>
@MainActor
final class EssaiHarness: ObservableObject {
    static let shared = EssaiHarness()
    static var enabled: Bool { ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI"] != nil }

    /// Indexeur factice local (copie d'essai seulement, URL complète de son API Torznab) : les essais de
    /// « Télécharger » ne touchent jamais un vrai indexeur.
    nonisolated static var fakeTracker: String? {
        let env = ProcessInfo.processInfo.environment
        guard env["STRAPONTIN_ESSAI"] != nil, let base = env["STRAPONTIN_ESSAI_TORZNAB"], base.hasPrefix("http://127.0.0.1:") else { return nil }
        return base
    }

    /// Essai du vrai rendu gpu-next ; sinon le lecteur d'essai n'a pas de fenêtre vidéo.
    nonisolated static var realRendering: Bool { ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_RENDU"] != nil }
    /// Ni son, ni Dock, ni premier plan.
    nonisolated static var playerOptions: [(String, String)] {
        [("ao", "null"), ("focus-on", "never"), ("macos-app-activation-policy", "accessory"), ("input-media-keys", "no")]
    }

    /// Fenêtre d'essai invisible et traversée par les clics : l'utilisateur n'est pas gêné et ne peut pas cliquer dedans.
    static func conceal(_ w: NSWindow) {
        if w.identifier?.rawValue == WebSolver.hiddenWindowId { return }   // déjà hors écran ; transparente, Cloudflare bloque
        // STRAPONTIN_ESSAI_VISIBLE : fenêtre affichée (toujours traversée par les clics), pour une vraie capture de l'écran
        let visible = ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_VISIBLE"] != nil
        if !visible, w.alphaValue != 0 { w.alphaValue = 0 }
        if !w.ignoresMouseEvents { w.ignoresMouseEvents = true }
    }

    static func stayInBackground() {
        guard enabled else { return }
        NSApp.setActivationPolicy(.accessory)
        NotificationCenter.default.addObserver(forName: NSApplication.didUpdateNotification, object: nil, queue: .main) { _ in
            MainActor.assumeIsolated { NSApp.windows.forEach(conceal) }
        }
    }

    enum Command: Equatable { case tab(TopTab), open(String), back, search(String), step(Int) }
    @Published var command: Command?
    @Published private(set) var serial = 0

    private init() {
        guard Self.enabled else { return }
        DistributedNotificationCenter.default().addObserver(forName: .init("io.github.kryz3.strapontin.essai.cmd"), object: nil, queue: .main) { n in
            guard let s = n.object as? String else { return }
            MainActor.assumeIsolated { EssaiHarness.shared.handle(s) }
        }
    }

    private func handle(_ s: String) {
        let (verb, arg) = s.firstIndex(of: ":").map { (String(s[..<$0]), String(s[s.index(after: $0)...])) } ?? (s, "")
        switch verb {
        case "tab":
            let map: [String: TopTab] = ["home": .home, "movies": .movies, "shows": .shows, "discover": .myList, "maliste": .myList,
                                         "downloads": .downloads, "search": .search, "foryou": .forYou, "direct": .live]
            if let t = map[arg] { send(.tab(t)) }
        case "open": send(.open(arg))
        case "back": send(.back)
        case "search": send(.search(arg))
        case "snap": snapshot(to: arg)
        case "snap-window":   // snap-window:<début du titre>|<chemin.png> : une autre fenêtre (réglages, vérification)
            let p = arg.split(separator: "|", maxSplits: 1).map(String.init)
            if p.count == 2, let w = NSApp.windows.first(where: { $0.title.hasPrefix(p[0]) && $0.contentView != nil }) {
                snapshot(w, to: p[1])
            } else { print("ESSAI fenêtre introuvable", arg, NSApp.windows.map(\.title)); fflush(stdout) }
        case "vue-reglages":   // vue-reglages:<chemin.png> : Réglages › Recherche, rendus dans une fenêtre d'essai
            let host = NSHostingView(rootView: TrackerSettings().frame(width: 720, height: 1300))
            let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 720, height: 1300), styleMask: [.titled], backing: .buffered, defer: false)
            w.title = "Essai réglages"
            w.isReleasedWhenClosed = false
            w.contentView = host
            w.appearance = NSAppearance(named: .darkAqua)
            w.orderFront(nil)
            Self.conceal(w)
            let path = arg
            DispatchQueue.main.asyncAfter(deadline: .now() + 25) { self.snapshot(w, to: path); w.close() }
        case "reglages":   // reglages:indexer : ouvre les réglages sur cet onglet
            UserDefaults.standard.set(arg, forKey: SettingsTab.key)
            NSApp.sendAction(Selector(("showSettingsWindow:")), to: nil, from: nil)
        case "indexeur":   // indexeur:<texte> : recherche dans l'onglet Indexeur (toutes les sources)
            TrackerModel.shared.search(arg, kind: nil)
        case "verification":   // verification:<hôte> : comme le bouton « Ouvrir la vérification »
            WebSolver.shared.showChallenge(arg)
        case "lien":   // lien:<source> : le magnet du premier résultat de cette source (sans rien télécharger)
            Task {
                let t = TrackerModel.shared
                guard let ix = t.indexers.first(where: { $0.name == arg }),
                      let item = t.results.first(where: { $0.sourceId == ix.id }), let src = t.makeSource(ix) else {
                    print("ESSAI lien : aucun résultat de", arg); fflush(stdout); return
                }
                do {
                    let p = try await src.fetchTorrent(item)
                    switch p {
                    case .magnet(let m): print("ESSAI lien \(arg) : magnet ok (\(m.prefix(60))…) pour", item.title)
                    case .file(let d, _): print("ESSAI lien \(arg) : fichier .torrent de \(d.count) octets pour", item.title)
                    }
                } catch { print("ESSAI lien \(arg) : échec", error.localizedDescription) }
                fflush(stdout)
            }
        case "catalogue":   // vérifie les sites publics de la liste Prowlarr, puis « catalogue-bilan »
            Task { await TrackerModel.shared.loadCatalog() }
        case "catalogue-bilan":
            let t = TrackerModel.shared
            let pub = t.catalog.filter(\.isPublic)
            print("ESSAI catalogue publics=\(pub.count) vérifiés=\(pub.filter { t.isVerified($0.id) }.count) écartés=\(pub.filter { t.unsupportedReason($0.id) != nil }.count) en cours=\(t.screening.map { "\($0.done)/\($0.total)" } ?? "non") navigateur=\(t.browserHosts.sorted())")
            for e in pub { if let r = t.unsupportedReason(e.id) { print("ESSAI écarté \(e.id) | \(r.prefix(160))") } }
            for e in pub where t.isVerified(e.id) { print("ESSAI ok \(e.id)") }
            fflush(stdout)
        // cast (copie d'essai, fausse télé sur la boucle locale : STRAPONTIN_ESSAI_SSDP=127.0.0.1:port)
        case "cast-chercher":
            Task {
                await CastController.shared.scan()
                let c = CastController.shared
                print("ESSAI cast télés", c.devices.map { "\($0.name) [\($0.model ?? "?")] \($0.host) veille=\($0.standby) dlna=\($0.dlna != nil) samsung=\($0.isSamsung) hls=\($0.capabilities.acceptsHLS) types=\($0.capabilities.mimeTypes.sorted().joined(separator: ","))" },
                      "problème:", c.scanProblem ?? "-"); fflush(stdout)
            }
        case "lecteur-fichier":   // lecteur-fichier:<chemin> : lit un fichier dans le lecteur
            PlayerController.play([PlayItem(path: arg, title: (arg as NSString).lastPathComponent, start: 0)])
        case "lecteur-direct":    // lecteur-direct:<url> : une « chaîne » (flux continu)
            let e = IPTVEntry(id: "essai-1", name: "Chaîne d'essai", url: arg, tvgId: nil, logo: nil, group: "Essai", number: 1, kind: .live, playlist: "essai")
            let item = PlayItem(path: arg, title: e.name, subtitle: e.group, start: 0,
                                live: LiveInfo(entry: e, alternates: [], userAgent: "Strapontin-Essai/1", referer: ""))
            PlayerController.play([item])
        case "caster-lecteur":    // comme le bouton « Envoyer » du lecteur, vers la première télé trouvée
            if let d = CastController.shared.devices.first { PlayerController.current?.castTo(d) }
            else { print("ESSAI cast : aucune télé"); fflush(stdout) }
        case "tele-bouton":   // tele-bouton:<chemin> : comme « Regarder sur la télé › [télé] » à côté de « Lire »
            if let d = CastController.shared.lastDevice ?? CastController.shared.devices.first {
                CastController.shared.playOnTV(d) { PlayerController.play([PlayItem(path: arg, title: (arg as NSString).lastPathComponent, start: 0)]) }
            }
        case "quitter": NSApp.terminate(nil)
        case "cast-vers":   // cast-vers:<IP de la télé>|<chemin> : seulement cette télé-là, jamais une autre
            let p = arg.split(separator: "|", maxSplits: 1).map(String.init)
            guard p.count == 2 else { return }
            if let d = CastController.shared.devices.first(where: { $0.host == p[0] && !$0.standby && $0.dlna != nil }) {
                CastController.shared.playOnTV(d) { PlayerController.play([PlayItem(path: p[1], title: (p[1] as NSString).lastPathComponent, start: 0)]) }
            } else { print("ESSAI cast : télé \(p[0]) introuvable ou en veille"); fflush(stdout) }
        case "touche":   // touche:KEY_VOLUP : la télécommande Samsung de la télé en cours
            if let k = RemoteKey(rawValue: arg) { CastController.shared.press(k) }
        case "cast-etat":
            let s = CastController.shared.session
            print("ESSAI cast état", s.phase, "pos", Int(s.position), "durée", s.duration.map { Int($0) } ?? -1, "vol", s.volume ?? -1,
                  "plan", s.plan?.reason ?? "-", "lue", s.fetched); fflush(stdout)
        case "cast-cmd":   // pause | lecture | avance:<s> | aller:<s> | volume:<n> | suivant | precedent | stop
            let s = CastController.shared.session
            let p = arg.split(separator: ":").map(String.init)
            Task {
                switch p[0] {
                case "pause", "lecture": await s.togglePause()
                case "avance": await s.skip(Double(p[1]) ?? 10)
                case "aller": await s.seek(to: Double(p[1]) ?? 0)
                case "volume": await s.setVolume(Int(p[1]) ?? 20)
                case "suivant": await s.step(1)
                case "precedent": await s.step(-1)
                case "stop": await s.stop()
                case "st": await s.setSubtitles(p[1] == "non" ? .none : .embedded(Int(p[1]) ?? 0))   // st:<piste>|non
                case "st-fichier": await s.setSubtitles(.file(URL(fileURLWithPath: p.dropFirst().joined(separator: ":"))))
                case "decale": await s.shiftSubtitles(by: Double(p[1]) ?? 0.5)
                case "son": await s.setAudioTrack(Int(p[1]) ?? 1)
                case "pistes": print("ESSAI pistes", s.tracks.map { "\($0.index):\($0.kind == .audio ? "son" : "st"):\($0.label)" }); fflush(stdout)
                default: break
                }
            }
        case "vue-telecommande":   // vue-telecommande:<chemin.png> : la fenêtre de la télécommande en cours
            if let w = NSApp.windows.first(where: { $0.title == "Télécommande" }) { snapshot(w, to: arg) }
            else { print("ESSAI pas de télécommande ouverte"); fflush(stdout) }
        case "vue-cast":   // vue-cast:<chemin.png> : la liste des télés, rendue pour la capture
            let host = NSHostingView(rootView: CastPicker { _ in }.frame(width: 340, height: 260).background(Color(nsColor: .windowBackgroundColor)))
            let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 340, height: 260), styleMask: [.titled], backing: .buffered, defer: false)
            w.title = "Essai cast"
            w.isReleasedWhenClosed = false
            w.contentView = host
            w.appearance = NSAppearance(named: .darkAqua)
            w.orderFront(nil)
            Self.conceal(w)
            let path = arg
            DispatchQueue.main.asyncAfter(deadline: .now() + 5) { self.snapshot(w, to: path); w.close() }
        case "sources-etat":   // état de chaque source, pour le journal d'essai
            Task {
                let t = TrackerModel.shared
                await t.recheckSidelined()
                print("ESSAI sources", t.indexers.map { "\($0.name)=\(t.sidelined[$0.id] != nil ? "pause" : "ok")" }.joined(separator: " "),
                      "| navigateur:", t.browserHosts.sorted(), "| dns:", t.dnsHosts, "| humain:", WebSolver.shared.waitingHuman.sorted(),
                      "| alertes:", t.sourceWarnings ?? "-")
                fflush(stdout)
            }
        case "dump-search":
            // diagnostic : où est le champ de recherche de la barre d'outils, et est-il visible ?
            for w in NSApp.windows {
                func walk(_ v: NSView) {
                    if v is NSSearchField { print("NSSearchField", w.title, v.frame, "hidden:", v.isHiddenOrHasHiddenAncestor, "window:", v.window != nil) }
                    v.subviews.forEach(walk)
                }
                if let root = w.contentView?.superview { walk(root) }
                print("fenêtre", w.title, "items barre d'outils:", w.toolbar?.items.map { "\($0.itemIdentifier.rawValue)" } ?? [],
                      "visibles:", w.toolbar?.visibleItems?.map { $0.itemIdentifier.rawValue } ?? [])
            }
            fflush(stdout)
        case "add-file": DownloadsModel.shared.add(files: [URL(fileURLWithPath: arg)], to: nil)
        case "add-magnet": DownloadsModel.shared.add(links: [arg], to: nil)
        // mêmes appels que les feuilles « Corriger la fiche », « Rattacher », « Annuler », « Supprimer »
        case "assign", "attach":
            let p = arg.split(separator: "|").map(String.init)
            guard p.count == 3, let k = MediaKind(rawValue: p[1]), let id = Int(p[2]) else { return }
            if verb == "attach" { DownloadsModel.shared.assign(hash: p[0], kind: k, tmdbId: id) }
            else if let item = LibraryStore.shared.item(id: p[0]) { Task { await LibraryStore.shared.assign(item, kind: k, tmdbId: id) } }
        case "cancel": DownloadsModel.shared.cancel([arg], deleteFiles: true)
        case "pause": DownloadsModel.shared.pause([arg])
        case "resume": DownloadsModel.shared.resume([arg])
        case "attach-episode":
            let p = arg.split(separator: "|").map(String.init)
            guard p.count == 4, let id = Int(p[1]), let s = Int(p[2]), let e = Int(p[3]) else { return }
            DownloadsModel.shared.assign(hash: p[0], kind: .tv, tmdbId: id, season: s, episode: e)
        case "season":
            let p = arg.split(separator: "|").compactMap { Int($0) }
            if p.count == 2 { SeriesModel.of(p[0]).selected = p[1] }
        case "step": if let n = Int(arg) { send(.step(n)) }
        case "scroll": scroll(by: CGFloat(Double(arg) ?? 0))
        // les boutons Télécharger, seulement avec l'indexeur factice : jamais un vrai indexeur
        case "grab-episode", "grab-season", "grab-missing", "follow-check":
            let p = arg.split(separator: "|").compactMap { Int($0) }
            guard Self.fakeTracker != nil, let id = p.first else { return }
            let series = SeriesModel.of(id)
            switch verb {
            case "grab-episode": if p.count == 3 { series.downloadEpisode(season: p[1], episode: p[2]) }
            case "grab-season": if p.count == 2 { series.downloadSeason(p[1]) }
            case "grab-missing": if p.count == 2 { series.downloadMissing(p[1]) }
            default:
                guard let m = series.media else { return }
                TrackerModel.shared.follow(m, backfill: false)
                Task { await TrackerModel.shared.checkNew() }
            }
        case "pourtoi":   // pourtoi:like|dislike|seen sur la première carte, ou pourtoi:etat
            let m = ForYouModel.shared
            if let r = FeedReaction(rawValue: arg), let first = m.cards.first { m.react(first, r) }
            print("ESSAI pourtoi", m.cards.prefix(8).map { "\($0.title) [\($0.genreIds.first ?? 0)] ← \($0.because ?? "découverte")" }.joined(separator: " | "))
            fflush(stdout)
        case "bienvenue": GoTo.open("welcome")
        case "guide": UserDefaults.standard.set(arg == "oui", forKey: "liveGuideMode")   // En direct : Chaînes / Guide
        case "titre":   // titre:tv:33050:1:4 → état du titre, toutes sources
            if let k = TitleKey(id: arg) {
                let p = Watch.point(k)
                print("ESSAI titre \(k.id) pos=\(Int(p?.position ?? -1)) vu=\(p?.watched ?? false) fichiers=\(Watch.files(k).count)"); fflush(stdout)
            }
        case "sources", "choisir":   // sources:<titre>|<nom> : sources dans l'ordre ; choisir:<titre>|<nom>|<n> : comme le menu « Lire depuis »
            let p = arg.split(separator: "|").map(String.init)
            if p.count >= 2, let k = TitleKey(id: p[0]) {
                Task {
                    let list = await Sources.all(k, titles: [p[1]], year: nil)
                    if verb == "choisir", p.count == 3, let i = Int(p[2]), i < list.count { Sources.remember(list[i], key: k, among: list) }
                    let now = Sources.arrange(list, key: k)
                    print("ESSAI sources \(k.id)", now.map(\.label).joined(separator: " / ")); fflush(stdout)
                }
            }
        case "choix":   // choix:<clé> : ce qui est retenu pour ce titre
            print("ESSAI choix \(arg)", MyPrefs.shared.summary(arg, kind: arg.hasPrefix("tv") ? .tv : .movie) ?? "aucun",
                  "| téléchargement :", MyPrefs.shared.grab(arg).languages.first?.rawValue ?? "?", MyPrefs.shared.grab(arg).quality.rawValue,
                  "| lecteur :", MyPrefs.shared.trackCodes(arg).audio, "/", MyPrefs.shared.trackCodes(arg).subs, MyPrefs.shared.trackCodes(arg).matching)
            fflush(stdout)
        case "choix-langue":   // choix-langue:<clé>|VOSTFR
            let p = arg.split(separator: "|").map(String.init)
            if p.count == 2 { MyPrefs.shared.update(p[0]) { $0.language = LanguagePref(rawValue: p[1]) } }
        case "reinit": MyPrefs.shared.reset(arg)
        case "pref-langue": if let l = LanguagePref(rawValue: arg) { MyPrefs.shared.mine.language = l }
        case "suivre":   // la rangée « À suivre »
            print("ESSAI suivre", ContinueWatching.entries(kind: nil).map { "\($0.key.id)@\(Int($0.fraction * 100))%" }.joined(separator: " ")); fflush(stdout)
        case "meilleure":   // meilleure:<titre>|<nom> : comme un clic sur une carte « À suivre »
            let p = arg.split(separator: "|").map(String.init)
            if p.count == 2, let k = TitleKey(id: p[0]) { Task { _ = await Watch.playBest(k, title: p[1], year: nil) } }
        case "streaming":   // streaming:<titre>|<nom> : comme « Regarder en streaming » (film) ou le bouton d'un épisode
            let p = arg.split(separator: "|").map(String.init)
            if p.count == 2, let k = TitleKey(id: p[0]) {
                Task {
                    if k.kind == .movie, let r = IPTVVOD.find(.movie, tmdbId: k.tmdbId, titles: [p[1]], year: nil).first, let u = IPTVStore.shared.url(of: r) {
                        IPTVVOD.play(url: u, mediaKey: k.mediaKey, title: p[1], progressKey: Watch.streamKey(k))
                    } else if let e = k.episode {
                        await SeriesStreams.of(k.tmdbId).load(tmdbId: k.tmdbId, titles: [p[1]], year: nil)
                        if let v = SeriesStreams.of(k.tmdbId).episode(season: e.season, episode: e.episode) {
                            IPTVVOD.play(url: v.url, mediaKey: k.mediaKey, title: p[1], subtitle: "S\(e.season)E\(e.episode)", progressKey: Watch.streamKey(k))
                        }
                    }
                }
            }
        case "vu":   // vu:<titre>|oui|non
            let p = arg.split(separator: "|").map(String.init)
            if p.count == 2, let k = TitleKey(id: p[0]) { Watch.setWatched(k, p[1] == "oui") }
        case "chercher-chaine", "pays":   // comme la frappe dans la recherche d'« En direct » / un clic dans la barre des pays
            if verb == "pays" { IPTVStore.shared.country = arg.isEmpty ? nil : arg }
            else { NotificationCenter.default.post(name: .essaiLiveQuery, object: arg) }
        case "chaine":   // chaine:<nom exact> : comme un clic sur la chaîne
            if let e = IPTVStore.shared.channels.first(where: { $0.name == arg }) { PlayerController.playLive(e) }
        case "qualite":   // qualite:<clé de fiche>|<choix> : comme le menu de la cloche
            let p = arg.split(separator: "|").map(String.init)
            if p.count == 2 { TrackerModel.shared.setQuality(QualityChoice(rawValue: p[1]), for: p[0]) }
        case "lire", "reprendre":
            if let item = LibraryStore.shared.items.first(where: { i in i.files.contains { $0.fileName == arg } }),
               let f = item.files.first(where: { $0.fileName == arg }) {
                play(item, from: f, resume: verb == "reprendre")
            } else {
                print("ESSAI introuvable", arg); fflush(stdout)
            }
        case "player":
            PlayerController.current?.trial(arg)
        case "player-snap":
            PlayerController.current?.trialSnapshot(to: arg)
        case "delete-item":
            if let item = LibraryStore.shared.item(id: arg) { Task { _ = try? await MediaDeleter.delete(item.files, permanently: true) } }
        default: break
        }
    }

    private func send(_ c: Command) { command = c; serial += 1 }

    /// Fait défiler la page affichée (la plus grande zone qui défile verticalement).
    private func scroll(by dy: CGFloat) {
        guard let root = NSApp.windows.first(where: { $0.isVisible && $0.frame.width > 400 })?.contentView else { return }
        var found: [NSScrollView] = []
        func walk(_ v: NSView) {
            if let s = v as? NSScrollView, !s.isHiddenOrHasHiddenAncestor, let d = s.documentView,
               d.frame.height > s.contentView.bounds.height + 1 { found.append(s) }
            v.subviews.forEach(walk)
        }
        walk(root)
        guard let s = found.last(where: { $0.frame.height > root.bounds.height / 2 }), let d = s.documentView else { return }
        let top = min(max(0, s.contentView.bounds.origin.y + dy), max(0, d.frame.height - s.contentView.bounds.height))
        s.contentView.scroll(to: NSPoint(x: 0, y: top))
        s.reflectScrolledClipView(s.contentView)
    }

    private func snapshot(_ win: NSWindow, to path: String) {
        guard let view = win.contentView?.superview ?? win.contentView,
              let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return }
        view.cacheDisplay(in: view.bounds, to: rep)
        try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
    }

    /// Image de la fenêtre principale (barre d'outils comprise), en 2x.
    private func snapshot(to path: String) {
        guard let win = NSApp.windows.first(where: { $0.identifier?.rawValue.hasPrefix("main") == true })
                ?? NSApp.windows.first(where: { $0.isVisible && $0.contentView != nil && $0.frame.width > 400 }),
              let view = win.contentView?.superview ?? win.contentView,
              let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return }
        view.cacheDisplay(in: view.bounds, to: rep)
        try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
    }
}

extension Notification.Name {
    static let essaiLiveQuery = Notification.Name("essaiLiveQuery")
}
