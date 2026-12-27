import CryptoKit
import Foundation
import Security

/// Un appareil (téléphone, tablette, ordinateur) relié au Mac par le QR code ou le code à 6 chiffres. Le Mac ne garde que l'empreinte de son jeton, jamais le jeton lui-même.
public struct PairedPhone: Codable, Identifiable, Equatable, Sendable {
    public var id: String
    public var name: String
    public var tokenHash: String
    public var pairedAt: Date
    public var lastSeen: Date?
}

/// L'appairage des appareils de l'app web : code à 6 chiffres à usage unique (dans le QR code, ou tapé sur un ordinateur),
/// puis jeton d'appareil posé en cookie.
///
/// Pourquoi un cookie : c'est la seule donnée qu'iOS (17.2 et plus) recopie de Safari vers l'icône de l'écran d'accueil.
/// Le localStorage, lui, n'est pas recopié : l'iPhone ne garde donc rien d'autre, tout vit sur le Mac.
public final class PhonePairing: @unchecked Sendable {
    /// Durée de validité d'un code de QR.
    public static let codeLifetime: TimeInterval = 120
    public static let cookieName = "strapontin_appareil"
    /// Le cookie dure un an ; le retirer dans les Réglages l'invalide côté Mac.
    public static let cookieMaxAge = 365 * 24 * 3600
    /// Après autant de codes faux, le code en cours est jeté : 6 chiffres ne se devinent pas en 5 essais.
    public static let maxWrongAttempts = 5

    public enum RedeemFailure: Error, Equatable {
        case unknown, expired, alreadyUsed
        /// Dit en clair, pour la page affichée sur l'iPhone.
        public var message: String {
            switch self {
            case .unknown: return "Ce code n'est pas celui affiché par le Mac (Réglages › App web)."
            case .expired: return "Ce code a expiré (il ne vaut que 2 minutes). Rescanne celui affiché sur le Mac."
            case .alreadyUsed: return "Ce code a déjà servi : chaque code ne relie qu'un seul iPhone. Rescanne le nouveau code affiché sur le Mac."
            }
        }
    }

    private let lock = NSLock()
    private let storeURL: URL?
    private var _phones: [PairedPhone] = []
    private var code: (value: String, until: Date)?
    private var usedCodes: Set<String> = []
    private var wrongAttempts = 0

    public init(storeURL: URL?) {
        self.storeURL = storeURL
        if let storeURL, let d = try? Data(contentsOf: storeURL) {
            let dec = JSONDecoder(); dec.dateDecodingStrategy = .iso8601
            _phones = (try? dec.decode([PairedPhone].self, from: d)) ?? []
        }
    }

    public var phones: [PairedPhone] { lock.lock(); defer { lock.unlock() }; return _phones }

    /// Le code en cours, ou un nouveau s'il a expiré ou servi.
    public func currentCode(now: Date = Date()) -> (value: String, until: Date) {
        lock.lock(); defer { lock.unlock() }
        if let c = code, c.until > now { return c }
        let c = (Self.randomDigits(6), now.addingTimeInterval(Self.codeLifetime))
        code = c
        wrongAttempts = 0
        return c
    }

    /// Échange un code du QR contre un jeton d'appareil (à poser en cookie). Le code ne sert qu'une fois.
    public func redeem(_ value: String, name: String, now: Date = Date()) -> Result<String, RedeemFailure> {
        let digits = value.filter(\.isNumber)
        lock.lock()
        guard let c = code, c.value == digits else {
            if usedCodes.contains(digits) { lock.unlock(); return .failure(.alreadyUsed) }
            wrongAttempts += 1
            if wrongAttempts >= Self.maxWrongAttempts { code = nil; wrongAttempts = 0 }
            lock.unlock(); return .failure(.unknown)
        }
        guard c.until > now else { lock.unlock(); return .failure(.expired) }
        usedCodes.insert(digits)
        code = nil
        let token = Self.randomString(bytes: 32)
        _phones.append(PairedPhone(id: UUID().uuidString, name: name, tokenHash: Self.hash(token), pairedAt: now, lastSeen: now))
        lock.unlock()
        save()
        return .success(token)
    }

    /// L'iPhone qui présente ce jeton (et note qu'on vient de le voir), ou nil s'il n'est pas (ou plus) relié.
    @discardableResult
    public func phone(forToken token: String?, now: Date = Date()) -> PairedPhone? {
        guard let token, !token.isEmpty else { return nil }
        let h = Self.hash(token)
        lock.lock()
        guard let i = _phones.firstIndex(where: { $0.tokenHash == h }) else { lock.unlock(); return nil }
        let stale = _phones[i].lastSeen.map { now.timeIntervalSince($0) > 60 } ?? true
        _phones[i].lastSeen = now
        let p = _phones[i]
        lock.unlock()
        if stale { save() }  // pas une écriture par requête vidéo
        return p
    }

    public func remove(id: String) {
        lock.lock(); _phones.removeAll { $0.id == id }; lock.unlock()
        save()
    }

    /// Le jeton lu dans l'en-tête Cookie d'une requête.
    public static func token(fromCookieHeader header: String?) -> String? {
        guard let header else { return nil }
        for part in header.split(separator: ";") {
            let kv = part.split(separator: "=", maxSplits: 1).map { $0.trimmingCharacters(in: .whitespaces) }
            if kv.count == 2, kv[0] == cookieName { return kv[1] }
        }
        return nil
    }

    /// L'en-tête Set-Cookie du jeton. Pas de « Secure » : la page est en http local, le cookie ne serait jamais renvoyé.
    public static func setCookieHeader(token: String) -> String {
        "\(cookieName)=\(token); Max-Age=\(cookieMaxAge); Path=/; HttpOnly; SameSite=Lax"
    }

    /// Un nom lisible tiré de l'User-Agent (« iPhone », « iPad »…).
    public static func deviceName(userAgent: String?) -> String {
        let ua = userAgent ?? ""
        if ua.contains("iPhone") { return "iPhone" }
        if ua.contains("iPad") { return "iPad" }
        if ua.contains("Android") { return "Téléphone Android" }
        if ua.contains("Macintosh") || ua.contains("Windows") || ua.contains("Linux") { return "Ordinateur" }
        return "Appareil"
    }

    static func hash(_ token: String) -> String {
        SHA256.hash(data: Data(token.utf8)).map { String(format: "%02x", $0) }.joined()
    }

    static func randomDigits(_ n: Int) -> String {
        (0..<n).map { _ in String(Int.random(in: 0...9, using: &SecureRandom.shared)) }.joined()
    }

    static func randomString(bytes: Int) -> String {
        var b = [UInt8](repeating: 0, count: bytes)
        _ = SecRandomCopyBytes(kSecRandomDefault, bytes, &b)
        return Data(b).base64EncodedString().replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }

    private func save() {
        guard let storeURL else { return }
        let enc = JSONEncoder(); enc.dateEncodingStrategy = .iso8601
        lock.lock(); let d = try? enc.encode(_phones); lock.unlock()
        guard let d else { return }
        try? FileManager.default.createDirectory(at: storeURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? d.write(to: storeURL, options: [.atomic])
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: storeURL.path)
    }
}

/// Générateur aléatoire du système (SecRandomCopyBytes), pour les codes d'appairage.
struct SecureRandom: RandomNumberGenerator {
    static var shared = SecureRandom()
    mutating func next() -> UInt64 {
        var x: UInt64 = 0
        _ = withUnsafeMutableBytes(of: &x) { SecRandomCopyBytes(kSecRandomDefault, 8, $0.baseAddress!) }
        return x
    }
}
