import Foundation
import StrapontinCore

/// Compte OpenSubtitles facultatif : sans compte, 5 téléchargements par jour (vite atteints en enchaînant les
/// épisodes) ; avec un compte gratuit, 20. L'identifiant est dans les réglages, le mot de passe dans un fichier 0600
/// d'Application Support (comme la clé de l'indexeur), le jeton de connexion en mémoire seulement.
@MainActor
final class OpenSubtitlesAccount: ObservableObject {
    static let shared = OpenSubtitlesAccount()
    private let d = UserDefaults.standard
    private static let userKey = "openSubtitlesUser"

    @Published private(set) var username: String
    /// Connecté (jeton obtenu) ; message de la dernière tentative.
    @Published private(set) var connected = false
    @Published private(set) var status: String?
    /// Téléchargements permis par jour (compte), restants aujourd'hui, et quand le quota repart.
    @Published private(set) var allowed: Int?
    @Published private(set) var remaining: Int?
    @Published private(set) var resetAt: Date?

    private var token: String?
    private var lastAttempt = Date.distantPast

    static var passwordURL: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin/opensubtitles-password")
    }

    private init() {
        username = d.string(forKey: Self.userKey) ?? ""
    }

    var hasCredentials: Bool { !username.isEmpty && SecretFile.read(Self.passwordURL) != nil }

    private static var userAgent: String {
        "Strapontin v\(Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0")"
    }

    /// Un client prêt : connecté au compte s'il y en a un (connexion faite au besoin), sinon anonyme.
    func client() async -> OpenSubtitlesClient? {
        let key = AppSettings.shared.effectiveOpenSubtitlesKey
        guard !key.isEmpty else { return nil }
        let c = OpenSubtitlesClient(apiKey: key, userAgent: Self.userAgent, token: token)
        // pas plus d'une tentative par minute après un échec (l'API limite les connexions)
        if token == nil, hasCredentials, Date().timeIntervalSince(lastAttempt) > 60 {
            await login(using: c)
        }
        c.token = token
        return c
    }

    private func login(using c: OpenSubtitlesClient) async {
        guard let pw = SecretFile.read(Self.passwordURL), !username.isEmpty else { return }
        lastAttempt = Date()
        do {
            let r = try await c.login(username: username, password: pw)
            token = r.token
            allowed = r.allowed
            connected = true
            status = "Connecté" + (r.allowed.map { " : \($0) téléchargements par jour" } ?? "")
        } catch {
            token = nil
            connected = false
            status = "Connexion impossible : " + error.localizedDescription
        }
    }

    /// Enregistre l'identifiant et le mot de passe (saisis par l'utilisateur dans les Réglages), puis se connecte.
    func save(username user: String, password: String) async {
        let u = user.trimmingCharacters(in: .whitespacesAndNewlines)
        username = u
        d.set(u, forKey: Self.userKey)
        if !password.isEmpty { SecretFile.write(password, to: Self.passwordURL) }
        token = nil
        connected = false
        guard !u.isEmpty, SecretFile.read(Self.passwordURL) != nil else {
            status = "Identifiant et mot de passe nécessaires"
            return
        }
        let key = AppSettings.shared.effectiveOpenSubtitlesKey
        guard !key.isEmpty else { status = "Il faut aussi une clé API OpenSubtitles"; return }
        lastAttempt = .distantPast
        await login(using: OpenSubtitlesClient(apiKey: key, userAgent: Self.userAgent))
    }

    func logout() {
        token = nil
        connected = false
        username = ""
        d.removeObject(forKey: Self.userKey)
        try? FileManager.default.removeItem(at: Self.passwordURL)
        allowed = nil
        status = nil
    }

    /// Après un téléchargement ou un refus pour quota.
    func note(remaining r: Int?, resetAt: Date?) {
        if let r { remaining = r }
        if let resetAt { self.resetAt = resetAt }
    }

    /// Le jeton a été refusé (expiré) : nouvelle connexion au prochain appel.
    func tokenRejected() {
        token = nil
        connected = false
        lastAttempt = .distantPast
    }

    /// « Il reste 3 téléchargements aujourd'hui », si on le sait.
    var remainingText: String? {
        guard let r = remaining else { return nil }
        if r <= 0 { return "Plus de téléchargement OpenSubtitles aujourd'hui" }
        return "Il reste \(r) téléchargement\(r > 1 ? "s" : "") OpenSubtitles aujourd'hui"
    }
}
