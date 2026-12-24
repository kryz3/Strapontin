import Foundation

/// Le formulaire « Compte » d'un serveur IPTV (Xtream) : l'adresse de playlist à enregistrer, ou ce qui manque, dit
/// en clair (un bouton grisé sans explication ne doit pas arriver).
public enum XtreamForm {
    public enum Problem: Error, Equatable, Sendable {
        case missing([String])
        case badServer
        public var text: String {
            switch self {
            case .missing(let what):
                return "Il manque " + (what.count == 1 ? what[0] : what.dropLast().joined(separator: ", ") + " et " + what.last!) + "."
            case .badServer:
                return "L'adresse du serveur n'est pas valide (exemple : http://serveur:8080)."
            }
        }
    }

    /// Une adresse complète collée dans « Serveur » (…/get.php?username=…&password=…) : le serveur et les identifiants.
    public static func split(_ pasted: String) -> (server: String, username: String, password: String)? {
        let s = pasted.trimmingCharacters(in: .whitespacesAndNewlines)
        guard s.contains("username="), let c = URLComponents(string: s.contains("://") ? s : "http://" + s),
              let u = c.queryItems?.first(where: { $0.name == "username" })?.value,
              let p = c.queryItems?.first(where: { $0.name == "password" })?.value else { return nil }
        var base = URLComponents()
        base.scheme = c.scheme; base.host = c.host; base.port = c.port
        guard let b = base.string else { return nil }
        return (b, u, p)
    }

    /// L'adresse de playlist (get.php, identifiants encodés), ou ce qui ne va pas.
    /// Ce que le Mac a pu glisser dans un champ tapé ou collé : espaces insécables, « … » mis pour « ... ».
    static func clean(_ s: String) -> String {
        s.replacingOccurrences(of: "\u{00A0}", with: " ").replacingOccurrences(of: "\u{2026}", with: "...")
            .replacingOccurrences(of: "\u{200B}", with: "").trimmingCharacters(in: .whitespacesAndNewlines)
    }

    public static func source(server: String, username: String, password: String) -> Result<String, Problem> {
        var s = clean(server)
        let u = username.trimmingCharacters(in: .whitespacesAndNewlines)
        let p = password.trimmingCharacters(in: .whitespacesAndNewlines)
        var missing: [String] = []
        if s.isEmpty { missing.append("l'adresse du serveur") }
        if u.isEmpty { missing.append("l'identifiant") }
        if p.isEmpty { missing.append("le mot de passe") }
        if !missing.isEmpty { return .failure(.missing(missing)) }
        if !s.contains("://") { s = "http://" + s }
        while s.hasSuffix("/") { s.removeLast() }
        guard let parsed = URLComponents(string: s), parsed.host?.isEmpty == false,
              var c = URLComponents(string: s + "/get.php") else { return .failure(.badServer) }
        _ = parsed
        c.queryItems = [.init(name: "username", value: u), .init(name: "password", value: p),
                        .init(name: "type", value: "m3u_plus"), .init(name: "output", value: "ts")]
        guard let url = c.url?.absoluteString else { return .failure(.badServer) }
        return .success(url)
    }
}
