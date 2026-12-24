import Foundation
import Network

/// macOS demande l'accès au « réseau local » à chaque nouvelle signature de l'app. Tant qu'il est refusé (ou en attente
/// de réponse), l'app ne voit aucune télé : on le détecte pour le dire, au lieu d'un « aucune télé » trompeur.
/// Méthode de référence : une recherche Bonjour renvoie alors l'erreur « refusé par la politique » (PolicyDenied).
enum LocalNetworkAccess {
    enum State { case granted, denied, unknown }

    static func check(timeout: TimeInterval = 2) async -> State {
        await withCheckedContinuation { (k: CheckedContinuation<State, Never>) in
            let params = NWParameters()
            params.includePeerToPeer = false
            let b = NWBrowser(for: .bonjour(type: "_airplay._tcp", domain: "local."), using: params)
            let lock = NSLock()
            var done = false
            func finish(_ s: State) {
                lock.lock(); defer { lock.unlock() }
                guard !done else { return }
                done = true
                b.cancel()
                k.resume(returning: s)
            }
            b.stateUpdateHandler = { st in
                switch st {
                case .waiting(let e), .failed(let e):
                    if case .dns(let code) = e, code == -65570 { finish(.denied) }   // kDNSServiceErr_PolicyDenied
                case .ready: break
                default: break
                }
            }
            b.browseResultsChangedHandler = { results, _ in if !results.isEmpty { finish(.granted) } }
            b.start(queue: .global())
            DispatchQueue.global().asyncAfter(deadline: .now() + timeout) { finish(.unknown) }
        }
    }
}
