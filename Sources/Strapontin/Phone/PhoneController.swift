import AppKit
import CoreImage.CIFilterBuiltins
import StrapontinCore
import SwiftUI
import SystemConfiguration

/// La version iPhone vue du Mac : le serveur que l'iPhone ouvre, l'appairage par QR code, la liste des iPhone reliés
/// et ce que l'essai rapporte. Éteint tant que l'utilisateur ne l'allume pas dans Réglages › iPhone.
@MainActor
final class PhoneController: ObservableObject {
    static let shared = PhoneController()
    static let enabledKey = "phoneEnabled"

    @Published private(set) var running = false
    /// Pourquoi le serveur ne tourne pas, dit en clair (port pris, réseau…). nil si tout va bien.
    @Published private(set) var problem: String?
    @Published private(set) var phones: [PairedPhone] = []
    @Published private(set) var reports: [PhoneReport] = []
    @Published private(set) var code: (value: String, until: Date)?
    @Published private(set) var qrNamed: NSImage?
    @Published private(set) var qrIP: NSImage?

    let hostName: String
    private(set) var ipAddress: String?
    private let pairing: PhonePairing
    private var server: PhoneServer?
    private var api: WebAppAPI?
    private var refresh: Timer?
    private let logURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/Strapontin/iphone.log")

    private init() {
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Strapontin")
        pairing = PhonePairing(storeURL: support.appendingPathComponent("iphones.json"))
        hostName = Self.localHostName()
        phones = pairing.phones
    }

    var port: UInt16 { PhoneServer.defaultPort }
    var namedURL: String { "http://\(hostName):\(port)" }
    var ipURL: String? { ipAddress.map { "http://\($0):\(port)" } }

    /// À l'ouverture de l'app : relance le serveur si l'utilisateur l'avait allumé.
    func startIfEnabled() {
        if UserDefaults.standard.bool(forKey: Self.enabledKey) { start() }
    }

    func setEnabled(_ on: Bool) {
        UserDefaults.standard.set(on, forKey: Self.enabledKey)
        on ? start() : stop()
    }

    func start() {
        guard server == nil else { return }
        let site = PhoneSite(pairing: pairing, essaiMedia: Self.essaiMediaDir(), icon: Self.iconPNG(), macName: Host.current().localizedName ?? "Mac")
        site.onReport = { [weak self] r in Task { @MainActor in self?.add(r) } }
        site.onPaired = { [weak self] in Task { @MainActor in self?.phones = self?.pairing.phones ?? []; self?.renewCode() } }
        let api = WebAppAPI()
        api.log = { line in Task { @MainActor in PhoneController.shared.log(line) } }
        site.webApp = Self.webAppDir()
        site.api = { req in api.handle(req) }
        self.api = api
        let s = PhoneServer { req in site.handle(req) }
        s.onFailure = { [weak self] why in Task { @MainActor in self?.fail("Le serveur pour l'iPhone s'est arrêté : \(why)") } }
        do {
            try s.start(port: port, serviceName: "Strapontin (\(Host.current().localizedName ?? "Mac"))")
            server = s
            running = true
            problem = nil
            ipAddress = LocalAddress.toward("192.168.0.1")
            renewCode()
            // le QR change dès que le code expire ; l'adresse IP peut changer (Wi-Fi)
            refresh = Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { [weak self] _ in
                Task { @MainActor in self?.tick() }
            }
            log("serveur démarré sur \(namedURL) (IP \(ipAddress ?? "?"))")
        } catch {
            fail(error.localizedDescription)
        }
    }

    func stop() {
        refresh?.invalidate(); refresh = nil
        server?.stop(); server = nil
        api?.stopAll(); api = nil
        running = false
        code = nil; qrNamed = nil; qrIP = nil
        log("serveur arrêté")
    }

    func remove(_ p: PairedPhone) {
        pairing.remove(id: p.id)
        phones = pairing.phones
        log("appareil retiré : \(p.name)")
    }

    func clearReports() { reports = [] }

    private func fail(_ why: String) {
        server?.stop(); server = nil
        api?.stopAll(); api = nil
        running = false
        problem = why
        log("problème : \(why)")
    }

    private func tick() {
        if let c = code, c.until <= Date() { renewCode() }
        let ip = LocalAddress.toward("192.168.0.1")
        if ip != ipAddress { ipAddress = ip; renewCode(force: true) }
        phones = pairing.phones
    }

    private func renewCode(force: Bool = false) {
        let c = pairing.currentCode()
        guard force || code?.value != c.value else { return }
        code = c
        qrNamed = Self.qr("\(namedURL)/pair?c=\(c.value)")
        qrIP = ipURL.map { Self.qr("\($0)/pair?c=\(c.value)") } ?? nil
    }

    private func add(_ r: PhoneReport) {
        reports.insert(r, at: 0)
        if reports.count > 60 { reports.removeLast(reports.count - 60) }
        log("\(r.what) · \(r.detail) · appairé \(r.paired ? "oui" : "non")\(r.standalone.map { $0 ? " · icône" : " · Safari" } ?? "") · \(r.host ?? "")")
    }

    private func log(_ s: String) {
        let line = "\(ISO8601DateFormatter().string(from: Date())) \(s)\n"
        try? FileManager.default.createDirectory(at: logURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        if let h = try? FileHandle(forWritingTo: logURL) {
            h.seekToEndOfFile(); h.write(Data(line.utf8)); try? h.close()
        } else {
            try? Data(line.utf8).write(to: logURL)
        }
    }

    // MARK: outils

    /// « MacBook-Air-de-Paul-Jean.local » : le nom Bonjour, stable même quand l'adresse IP change.
    static func localHostName() -> String {
        if let n = SCDynamicStoreCopyLocalHostName(nil) as String?, !n.isEmpty { return n + ".local" }
        return ProcessInfo.processInfo.hostName
    }

    /// Les pages de l'app web (Resources/webapp).
    static func webAppDir() -> URL? {
        if let u = Bundle.main.url(forResource: "webapp", withExtension: nil) { return u }
        let dev = URL(fileURLWithPath: FileManager.default.currentDirectoryPath).appendingPathComponent("Resources/webapp")
        return FileManager.default.fileExists(atPath: dev.path) ? dev : nil
    }

    static func essaiMediaDir() -> URL? {
        if let u = Bundle.main.url(forResource: "phone-essai", withExtension: nil) { return u }
        // lancé hors bundle (swift run) : le dossier du dépôt
        let dev = URL(fileURLWithPath: FileManager.default.currentDirectoryPath).appendingPathComponent("Resources/phone-essai")
        return FileManager.default.fileExists(atPath: dev.path) ? dev : nil
    }

    /// L'icône de l'app en 180×180, pour l'écran d'accueil de l'iPhone.
    static func iconPNG() -> Data? {
        guard let src = NSApp.applicationIconImage else { return nil }
        let size = NSSize(width: 180, height: 180)
        guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 180, pixelsHigh: 180, bitsPerSample: 8,
                                         samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB,
                                         bytesPerRow: 0, bitsPerPixel: 0) else { return nil }
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
        // fond plein : iOS met du noir derrière une icône transparente
        NSColor(red: 0.055, green: 0.04, blue: 0.043, alpha: 1).setFill()
        NSRect(origin: .zero, size: size).fill()
        src.draw(in: NSRect(origin: .zero, size: size))
        NSGraphicsContext.restoreGraphicsState()
        return rep.representation(using: .png, properties: [:])
    }

    static func qr(_ text: String) -> NSImage? {
        let f = CIFilter.qrCodeGenerator()
        f.message = Data(text.utf8)
        f.correctionLevel = "M"
        guard let out = f.outputImage?.transformed(by: CGAffineTransform(scaleX: 10, y: 10)) else { return nil }
        let rep = NSCIImageRep(ciImage: out)
        let img = NSImage(size: rep.size)
        img.addRepresentation(rep)
        return img
    }
}
