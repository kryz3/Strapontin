import Foundation

/// Santé des sources, d'une recherche à l'autre (comme Prowlarr) : une source qui échoue 3 fois de suite est mise de
/// côté un moment (15 min, puis 30, 1 h… jusqu'à 6 h) ; les autres recherches ne l'attendent plus. À l'échéance, elle
/// est réessayée ; dès qu'elle répond, elle revient, et on le dit.
public actor SourceHealth {
    public struct State: Sendable, Equatable {
        public var failures = 0
        public var lastError: String?
        /// Mise de côté jusqu'à cette date.
        public var until: Date?
        /// Nombre de mises de côté d'affilée (la durée double à chaque fois).
        public var strikes = 0
    }

    public enum Event: Sendable, Equatable {
        case sidelined(id: String, until: Date, reason: String)
        case recovered(id: String)
    }

    public static let threshold = 3
    public static let firstPause: TimeInterval = 15 * 60
    public static let maxPause: TimeInterval = 6 * 3600

    private var states: [String: State] = [:]
    private let now: @Sendable () -> Date
    private var onEvent: (@Sendable (Event) -> Void)?

    public init(now: @escaping @Sendable () -> Date = Date.init) { self.now = now }

    public func observe(_ f: @escaping @Sendable (Event) -> Void) { onEvent = f }

    public func state(_ id: String) -> State { states[id] ?? State() }

    /// Mise de côté en cours (date de retour), ou nil.
    public func sidelinedUntil(_ id: String) -> Date? {
        guard let u = states[id]?.until, u > now() else { return nil }
        return u
    }

    public func succeeded(_ id: String) {
        let was = states[id]
        states[id] = State()
        if let was, was.strikes > 0 || was.until != nil { onEvent?(.recovered(id: id)) }
    }

    public func failed(_ id: String, reason: String) {
        var s = states[id] ?? State()
        s.failures += 1
        s.lastError = reason
        // réessayée après une mise de côté, toujours en panne : on repart pour plus longtemps
        let retrying = s.until != nil
        if s.failures >= Self.threshold || retrying {
            let pause = min(Self.firstPause * pow(2, Double(s.strikes)), Self.maxPause)
            s.strikes += 1
            s.until = now().addingTimeInterval(pause)
            s.failures = 0
            states[id] = s
            onEvent?(.sidelined(id: id, until: s.until!, reason: reason))
            return
        }
        states[id] = s
    }

    /// Toutes les sources mises de côté (pour l'affichage), avec leur date de retour et leur dernière erreur.
    public func sidelined() -> [String: (until: Date, reason: String)] {
        var out: [String: (until: Date, reason: String)] = [:]
        for (id, s) in states { if let u = s.until, u > now() { out[id] = (u, s.lastError ?? "") } }
        return out
    }

    /// Remet une source en jeu tout de suite (bouton « Réessayer maintenant »).
    public func reset(_ id: String) {
        if var s = states[id] { s.until = nil; s.failures = 0; states[id] = s }
    }
}
