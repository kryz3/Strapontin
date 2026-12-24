import Foundation

/// La vraie cause d'un échec réseau, dite en français (au lieu d'un « injoignable » qui couvre tout).
public enum NetworkReason {
    public static func describe(_ error: Error) -> String {
        guard let e = error as? URLError else { return error.localizedDescription }
        switch e.code {
        case .cannotFindHost, .dnsLookupFailed:
            return "nom de domaine introuvable (le site a changé d'adresse, ou ton FAI / tes DNS le bloquent)"
        case .timedOut: return "pas de réponse à temps"
        case .cannotConnectToHost: return "connexion refusée par le serveur"
        case .notConnectedToInternet: return "pas de connexion Internet"
        case .networkConnectionLost: return "connexion coupée en cours de route"
        case .secureConnectionFailed, .serverCertificateUntrusted, .serverCertificateHasBadDate,
             .serverCertificateNotYetValid, .serverCertificateHasUnknownRoot, .clientCertificateRejected:
            return "connexion sécurisée (TLS) impossible : certificat invalide, ou connexion interceptée par le FAI"
        case .badServerResponse, .cannotParseResponse: return "réponse illisible du serveur"
        case .httpTooManyRedirects, .redirectToNonExistentLocation: return "redirections en boucle"
        case .cancelled: return "requête annulée"
        default: return e.localizedDescription
        }
    }

    /// Une erreur quelconque, en phrase pour l'utilisateur : la cause réseau en clair plutôt que le texte du système.
    public static func message(_ error: Error) -> String {
        guard error is URLError else { return error.localizedDescription }
        let r = describe(error)
        return "Connexion impossible : " + r + "."
    }

    /// Sens d'un code HTTP d'erreur, pour l'utilisateur.
    public static func http(_ code: Int) -> String {
        switch code {
        case 401: return "accès refusé (identifiants demandés)"
        case 403: return "accès refusé"
        case 404: return "page introuvable"
        case 410: return "page supprimée"
        case 429: return "trop de requêtes, réessaie plus tard"
        case 500..<600: return "le site est en panne de son côté"
        default: return "erreur"
        }
    }
}
