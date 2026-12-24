import Foundation

/// Lit une page derrière une vérification anti-robot (Cloudflare) : un vrai navigateur l'ouvre, passe la vérification,
/// puis fait la requête lui-même (même empreinte, mêmes cookies). Celui de l'app est WebKit ; FlareSolverr en est un autre.
public protocol ChallengeSolver: Sendable {
    /// Le corps et le code HTTP de `url` (POST si `form`), lu par le navigateur.
    func fetch(_ url: URL, form: Data?) async throws -> (data: Data, status: Int)
}

/// Le site demande de cocher « Je suis humain » : seul un clic dans la fenêtre de vérification débloque.
public struct NeedsHuman: Error, Sendable { public let host: String; public init(host: String) { self.host = host } }

/// Comment on accède aux sites publics : qui passe Cloudflare, et ce qu'on a appris de chaque hôte.
public enum SiteAccess {
    nonisolated(unsafe) public static var solver: ChallengeSolver?
    private static let lock = NSLock()
    nonisolated(unsafe) private static var plain = Set<String>()
    nonisolated(unsafe) private static var browser = Set<String>()
    nonisolated(unsafe) private static var solvedHosts = Set<String>()
    /// Prévenu quand un site a été lu grâce au navigateur intégré (pour l'afficher sur la source).
    nonisolated(unsafe) public static var onSolved: (@Sendable (String) -> Void)?

    /// Identité neutre : beaucoup d'API (flux Torznab, JSON) bloquent un « faux Safari » mais laissent passer un client déclaré.
    public static let plainAgent = "Strapontin/0.1"

    static func remember(plain host: String) { lock.lock(); plain.insert(host); lock.unlock() }
    static func remember(browser host: String) { lock.lock(); browser.insert(host); lock.unlock() }
    static func usesPlain(_ host: String) -> Bool { lock.lock(); defer { lock.unlock() }; return plain.contains(host) }
    static func usesBrowser(_ host: String) -> Bool { lock.lock(); defer { lock.unlock() }; return browser.contains(host) }
    static func noteSolved(_ host: String) {
        lock.lock(); let first = solvedHosts.insert(host).inserted; lock.unlock()
        if first { onSolved?(host) }
    }
    /// Les hôtes passés par le navigateur intégré (affichés sur les sources).
    public static var solved: Set<String> { lock.lock(); defer { lock.unlock() }; return solvedHosts }

    /// Une page de vérification anti-robot (Cloudflare, DDoS-Guard) plutôt que le contenu.
    public static func isChallenge(_ body: String, headers: HTTPURLResponse?) -> Bool {
        if headers?.value(forHTTPHeaderField: "cf-mitigated") == "challenge" { return true }
        let head = body.prefix(4000).lowercased()
        return head.contains("just a moment...") || head.contains("cf-chl-") || head.contains("challenge-platform")
            || head.contains("ddos-guard")
    }
}

/// FlareSolverr (https://github.com/FlareSolverr/FlareSolverr) : un Chrome piloté qui passe Cloudflare, à lancer à part.
public struct FlareSolverr: ChallengeSolver {
    public let address: URL
    let session: URLSession

    public struct Down: LocalizedError {
        public let address: String, reason: String
        public var errorDescription: String? { "FlareSolverr (\(address)) ne répond pas : \(reason)." }
    }
    public struct Failed: LocalizedError {
        public let message: String
        public var errorDescription: String? { "FlareSolverr n'a pas pu ouvrir la page : \(message)." }
    }

    /// `address` : « localhost:8191 », « http://nas.local:8191 »… (vide = pas de FlareSolverr).
    public init?(address: String, timeout: TimeInterval = 70) {
        var a = address.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !a.isEmpty else { return nil }
        if !a.contains("://") { a = "http://" + a }
        guard var c = URLComponents(string: a), c.host != nil else { return nil }
        if c.path.isEmpty || c.path == "/" { c.path = "/v1" }
        guard let u = c.url else { return nil }
        self.address = u
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = timeout
        session = URLSession(configuration: cfg)
    }

    var label: String { (address.host ?? "") + (address.port.map { ":\($0)" } ?? "") }

    public func fetch(_ url: URL, form: Data?) async throws -> (data: Data, status: Int) {
        var body: [String: Any] = ["cmd": form == nil ? "request.get" : "request.post", "url": url.absoluteString, "maxTimeout": 60000]
        if let form { body["postData"] = String(decoding: form, as: UTF8.self) }
        var req = URLRequest(url: address)
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = try JSONSerialization.data(withJSONObject: body)
        let data: Data, resp: URLResponse
        do { (data, resp) = try await session.data(for: req) } catch {
            throw Down(address: label, reason: NetworkReason.describe(error))
        }
        let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
        let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        guard let json else {
            throw Down(address: label, reason: code == 404 ? "ce n'est pas l'adresse de FlareSolverr" : "réponse illisible (HTTP \(code))")
        }
        guard json["status"] as? String == "ok", let sol = json["solution"] as? [String: Any] else {
            throw Failed(message: (json["message"] as? String) ?? "erreur inconnue")
        }
        let page = (sol["response"] as? String) ?? ""
        return (Data(page.utf8), (sol["status"] as? Int) ?? 200)
    }

    /// Vérifie que FlareSolverr répond (pour le bouton « Tester » des réglages) ; renvoie sa version.
    public func check() async throws -> String {
        var root = URLComponents(url: address, resolvingAgainstBaseURL: false)!
        root.path = "/"
        let data: Data
        do { (data, _) = try await session.data(from: root.url!) } catch {
            throw Down(address: label, reason: NetworkReason.describe(error))
        }
        let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        guard let msg = json?["msg"] as? String, msg.lowercased().contains("flaresolverr") else {
            throw Down(address: label, reason: "ce n'est pas l'adresse de FlareSolverr")
        }
        return (json?["version"] as? String) ?? "?"
    }
}

/// FlareSolverr s'il est réglé, puis le navigateur intégré : le premier qui réussit.
public struct ChainedSolver: ChallengeSolver {
    let solvers: [ChallengeSolver]
    /// Prévenu quand FlareSolverr est réglé mais ne répond pas (le passage se fait quand même par le navigateur intégré).
    let onProblem: (@Sendable (String?) -> Void)?
    public init(_ solvers: [ChallengeSolver], onProblem: (@Sendable (String?) -> Void)? = nil) {
        self.solvers = solvers
        self.onProblem = onProblem
    }

    public func fetch(_ url: URL, form: Data?) async throws -> (data: Data, status: Int) {
        var last: Error = SiteIndexerError.challenge(url.host ?? "")
        for s in solvers {
            do {
                let r = try await s.fetch(url, form: form)
                if s is FlareSolverr { onProblem?(nil) }
                return r
            } catch let e as NeedsHuman {
                throw e
            } catch {
                if s is FlareSolverr { onProblem?(error.localizedDescription) }
                last = error
            }
        }
        throw last
    }
}
