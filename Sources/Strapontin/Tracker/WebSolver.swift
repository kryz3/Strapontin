import AppKit
import StrapontinCore
import SwiftUI
import WebKit

/// Le passe-Cloudflare de l'app : le moteur de Safari, dans une fenêtre invisible, ouvre le site et passe la vérification
/// anti-robot comme le ferait Safari ; la recherche est ensuite faite par cette page elle-même (mêmes cookies, même
/// empreinte). Une vue par site, gardée quelques minutes. Si le site demande de cocher « Je suis humain », rien ne
/// s'ouvre tout seul : l'app propose « Ouvrir la vérification » (showChallenge), un clic suffit et reste retenu.
@MainActor
final class WebSolver: NSObject, ChallengeSolver, WKNavigationDelegate {
    static let shared = WebSolver()
    /// Fenêtre invisible du passe-Cloudflare (la copie d'essai ne doit pas la rendre transparente).
    static let hiddenWindowId = "strapontin.webSolver"

    private final class Slot {
        let web: WKWebView
        let window: NSWindow
        var cleared = false
        var clearing: Task<Void, Error>?
        var lastUse = Date()
        /// L'adresse qui a montré la case à cocher (rouverte par showChallenge).
        var pending: URL?
        init(web: WKWebView, window: NSWindow) { self.web = web; self.window = window }
    }
    private var slots: [String: Slot] = [:]
    /// Vérifications en cours : deux à la fois au plus (une rafale de vérifications fait durcir Cloudflare).
    private var activeClears = 0
    private var janitor: Timer?

    /// Hôtes qui attendent un clic « Je suis humain » (affichés sur les sources, avec « Ouvrir la vérification »).
    @Published private(set) var waitingHuman: Set<String> = []
    /// Fenêtre de vérification ouverte (hôte), pour le message et la fermeture automatique.
    private var shown: (host: String, window: NSWindow)?

    nonisolated func fetch(_ url: URL, form: Data?) async throws -> (data: Data, status: Int) {
        try await run(url, form: form)
    }

    private func trace(_ s: String) {
        guard EssaiHarness.enabled else { return }
        print("ESSAI webkit", s); fflush(stdout)
    }

    private func run(_ url: URL, form: Data?) async throws -> (data: Data, status: Int) {
        guard let host = url.host else { throw URLError(.badURL) }
        let t0 = Date()
        defer { trace("\(host) \(url.path) en \(String(format: "%.1f", -t0.timeIntervalSinceNow)) s") }
        let slot = self.slot(host)
        slot.lastUse = Date()
        for attempt in 0..<2 {
            if !slot.cleared || attempt > 0 { try await clear(slot, host: host, url: form == nil ? url : origin(url)) }
            let r = try await pageFetch(slot.web, url: url, form: form)
            trace("\(host) réponse \(r.status), \(r.data.count) octets")
            if !SiteAccess.isChallenge(String(decoding: r.data.prefix(4000), as: UTF8.self), headers: nil) { return r }
            slot.cleared = false
        }
        throw SiteIndexerError.challenge(host)
    }

    private func origin(_ url: URL) -> URL {
        var c = URLComponents(url: url, resolvingAgainstBaseURL: false)!
        c.path = "/"; c.query = nil; c.fragment = nil
        return c.url ?? url
    }

    private func slot(_ host: String) -> Slot {
        if let s = slots[host] { return s }
        let cfg = WKWebViewConfiguration()
        cfg.websiteDataStore = .default()   // les cookies de passage (et les clics « humain ») restent d'une fois sur l'autre
        let web = WKWebView(frame: NSRect(x: 0, y: 0, width: 1100, height: 800), configuration: cfg)
        // hors de tous les écrans, mais pas masquée : une page masquée ou réduite ne passe pas la vérification
        let win = OffscreenWindow(contentRect: Self.offscreenFrame(), styleMask: [.borderless], backing: .buffered, defer: false)
        win.identifier = NSUserInterfaceItemIdentifier(Self.hiddenWindowId)
        win.isReleasedWhenClosed = false
        win.isExcludedFromWindowsMenu = true
        win.ignoresMouseEvents = true
        // ni sur l'espace plein écran du lecteur, ni dans Mission Control (« transient » la faisait suivre d'un espace à
        // l'autre : au passage en plein écran, macOS la ramenait au milieu de l'écran, page du site visible, 02/01)
        win.collectionBehavior = [.ignoresCycle, .fullScreenNone, .stationary]
        win.contentView = web
        win.orderBack(nil)
        win.setFrame(Self.offscreenFrame(), display: false)
        watchScreens()
        let s = Slot(web: web, window: win)
        slots[host] = s
        scheduleJanitor()
        return s
    }

    /// Ouvre `url` et attend que la vérification passe (20 s au plus).
    private func clear(_ slot: Slot, host: String, url: URL) async throws {
        if let t = slot.clearing { return try await t.value }
        let t = Task { @MainActor in
            while self.activeClears >= 2 { try? await Task.sleep(nanoseconds: 300_000_000) }
            self.activeClears += 1
            defer { slot.clearing = nil; self.activeClears -= 1 }
            slot.web.load(URLRequest(url: url))
            let start = Date()
            try? await Task.sleep(nanoseconds: 700_000_000)
            while Date().timeIntervalSince(start) < 20 {
                let state = await self.state(slot.web)
                if !slot.web.isLoading, !state.challenge {
                    slot.cleared = true
                    slot.pending = nil
                    self.waitingHuman.remove(host)
                    return
                }
                try? await Task.sleep(nanoseconds: 500_000_000)
            }
            let state = await self.state(slot.web, deep: true)
            self.trace("\(host) toujours en vérification après 20 s (case : \(state.checkbox))")
            if state.challenge, state.checkbox {
                slot.pending = url
                self.waitingHuman.insert(host)
                throw NeedsHuman(host: host)
            }
            if !state.challenge { slot.cleared = true; return }
            throw SiteIndexerError.challenge(host)
        }
        slot.clearing = t
        try await t.value
    }

    private struct PageState { var challenge: Bool; var checkbox: Bool }

    /// Où en est la page. Lu dans un monde JavaScript à part (invisible pour les scripts du site) et sans toucher aux
    /// variables de Cloudflare : la vérification repère qu'on les lit et ne passe plus (constaté en essai).
    /// `deep` : cherche aussi la case à cocher (une fois, à la fin de l'attente).
    private func state(_ web: WKWebView, deep: Bool = false) async -> PageState {
        let js = deep
            ? "return [document.title, !!document.querySelector('iframe[src*=\"challenges.cloudflare.com\"], .cf-turnstile')]"
            : "return [document.title, false]"
        let raw = (try? await web.callAsyncJavaScript(js, arguments: [:], in: nil, contentWorld: .defaultClient)) as? [Any] ?? []
        let title = (raw.first as? String) ?? ""
        let box = raw.count > 1 ? ((raw[1] as? NSNumber)?.boolValue ?? false) : false
        let waiting = title.isEmpty && web.isLoading
            || title.range(of: "just a moment|un instant|un momento|einen moment|attention required|checking your browser|ddos-guard|un moment",
                           options: [.regularExpression, .caseInsensitive]) != nil
        return PageState(challenge: waiting, checkbox: box)
    }

    /// La requête, faite par la page (même origine : les cookies de passage partent avec). Données en base64 : un .torrent passe aussi.
    private func pageFetch(_ web: WKWebView, url: URL, form: Data?) async throws -> (data: Data, status: Int) {
        let js = """
        const opt = {credentials: 'include'};
        if (body !== null) { opt.method = 'POST'; opt.body = body; opt.headers = {'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8'}; }
        const r = await fetch(u, opt);
        const b = new Uint8Array(await r.arrayBuffer());
        let s = ''; for (let i = 0; i < b.length; i += 0x8000) s += String.fromCharCode.apply(null, b.subarray(i, i + 0x8000));
        return [r.status, btoa(s)];
        """
        let body: Any = form.map { String(decoding: $0, as: UTF8.self) } ?? NSNull()
        do {
            let r = try await web.callAsyncJavaScript(js, arguments: ["u": url.absoluteString, "body": body],
                                                       in: nil, contentWorld: .page) as? [Any]
            let status = (r?.first as? NSNumber)?.intValue ?? 0
            let data = Data(base64Encoded: (r?.count ?? 0) > 1 ? (r?[1] as? String ?? "") : "") ?? Data()
            return (data, status)
        } catch {
            // autre origine (le site a redirigé ailleurs) : on lit la page elle-même
            guard form == nil else { throw SiteIndexerError.challenge(url.host ?? "") }
            web.load(URLRequest(url: url))
            let start = Date()
            while web.isLoading, Date().timeIntervalSince(start) < 20 { try? await Task.sleep(nanoseconds: 300_000_000) }
            let html = (try? await web.evaluateJavaScript("document.documentElement.outerHTML")) as? String ?? ""
            return (Data(html.utf8), 200)
        }
    }

    // MARK: case « Je suis humain »

    /// Montre la vérification du site : on coche la case, la fenêtre se ferme toute seule, et la source remarche.
    func showChallenge(_ host: String, then done: @escaping @MainActor () -> Void = {}) {
        let slot = self.slot(host)
        if shown?.host == host { shown?.window.makeKeyAndOrderFront(nil); NSApp.activate(); return }
        let url = slot.pending ?? URL(string: "https://\(host)/")!
        let win = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 760, height: 620),
                           styleMask: [.titled, .closable, .resizable], backing: .buffered, defer: false)
        win.title = "Vérification de \(host)"
        win.isReleasedWhenClosed = false
        let note = NSHostingView(rootView: HumanCheckHeader(host: host))
        let stack = NSStackView(views: [note, slot.web])
        stack.orientation = .vertical
        stack.spacing = 0
        note.setContentHuggingPriority(.required, for: .vertical)
        win.contentView = stack
        win.center()
        win.makeKeyAndOrderFront(nil)
        NSApp.activate()
        shown = (host, win)
        slot.web.load(URLRequest(url: url))
        Task { @MainActor in
            let start = Date()
            try? await Task.sleep(nanoseconds: 1_500_000_000)
            while Date().timeIntervalSince(start) < 300, win.isVisible {
                let st = await self.state(slot.web)
                // copie d'essai : la fenêtre reste un moment, le temps de la capture
                if !slot.web.isLoading, !st.challenge, !EssaiHarness.enabled || Date().timeIntervalSince(start) > 15 {
                    slot.cleared = true
                    slot.pending = nil
                    self.waitingHuman.remove(host)
                    break
                }
                try? await Task.sleep(nanoseconds: 700_000_000)
            }
            // la vue retourne dans sa fenêtre invisible (elle garde la page passée)
            win.orderOut(nil)
            slot.window.contentView = slot.web
            self.shown = nil
            if slot.cleared { done() }
        }
    }

    // MARK: ménage

    private func scheduleJanitor() {
        guard janitor == nil else { return }
        janitor = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { _ in
            Task { @MainActor in WebSolver.shared.sweep() }
        }
    }

    /// Un rectangle à gauche de tous les écrans (recalculé : les écrans changent).
    static func offscreenFrame() -> NSRect {
        let left = NSScreen.screens.map(\.frame.minX).min() ?? 0
        let bottom = NSScreen.screens.map(\.frame.minY).min() ?? 0
        return NSRect(x: left - 4000, y: bottom, width: 1100, height: 800)
    }

    /// Une fenêtre invisible qui se retrouve sur un écran (plein écran, écran branché ou débranché, changement d'espace)
    /// est renvoyée tout de suite hors des écrans.
    func keepOffscreen() {
        let screens = NSScreen.screens.map(\.frame)
        for s in slots.values where screens.contains(where: { $0.intersects(s.window.frame) }) {
            s.window.setFrame(Self.offscreenFrame(), display: false)
        }
    }

    private var watching = false
    private func watchScreens() {
        guard !watching else { return }
        watching = true
        let nc = NotificationCenter.default
        let again: @Sendable (Notification) -> Void = { _ in Task { @MainActor in WebSolver.shared.keepOffscreen() } }
        for n in [NSApplication.didChangeScreenParametersNotification, NSWindow.didEnterFullScreenNotification,
                  NSWindow.didExitFullScreenNotification, NSWindow.willEnterFullScreenNotification,
                  NSWindow.didChangeScreenNotification, NSWindow.didMoveNotification, NSApplication.didBecomeActiveNotification] {
            nc.addObserver(forName: n, object: nil, queue: .main, using: again)
        }
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.activeSpaceDidChangeNotification,
                                                          object: nil, queue: .main, using: again)
    }

    /// Une vue inutilisée depuis 5 minutes est fermée (les cookies restent : la prochaine fois passe plus vite).
    private func sweep() {
        keepOffscreen()
        for (host, s) in slots where Date().timeIntervalSince(s.lastUse) > 300 && s.clearing == nil && shown?.host != host {
            s.web.stopLoading()
            s.window.contentView = nil
            s.window.close()
            slots[host] = nil
        }
        if slots.isEmpty { janitor?.invalidate(); janitor = nil }
    }
}

extension WebSolver: ObservableObject {}

/// Fenêtre du passe-Cloudflare : macOS ne la ramène jamais sur un écran, et elle ne prend jamais la main.
final class OffscreenWindow: NSWindow {
    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect { frameRect }
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

private struct HumanCheckHeader: View {
    let host: String
    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: "hand.tap.fill").foregroundStyle(.orange).font(.system(size: 18))
            VStack(alignment: .leading, spacing: 2) {
                Text("Coche la case « Je suis humain » ci-dessous.").font(.system(size: 13, weight: .semibold))
                Text("\(host) le demande une fois ; la fenêtre se ferme toute seule ensuite et la recherche reprend.")
                    .font(.system(size: 12)).foregroundStyle(.secondary)
            }
            Spacer()
        }
        .padding(12)
        .frame(maxWidth: .infinity)
        .background(.regularMaterial)
    }
}
