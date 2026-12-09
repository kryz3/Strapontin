import Foundation

/// La liste des sites publics que décrit Prowlarr, pour en choisir un sans connaître le nom de sa définition.
/// Aucun site n'est nommé ici : tout vient du dépôt public des définitions, lu à la demande.
public enum SiteCatalog {
    public struct Entry: Codable, Hashable, Identifiable, Sendable {
        public var id: String
        public var name: String
        public var description: String
        public var language: String
        public var type: String
        public var isPublic: Bool { type == "public" }
        public init(id: String, name: String, description: String, language: String, type: String) {
            self.id = id; self.name = name; self.description = description; self.language = language; self.type = type
        }
    }

    static let listURL = URL(string: "https://api.github.com/repos/Prowlarr/Indexers/contents/definitions/v11")!

    /// L'en-tête d'une définition (ses premières lignes) : nom, description, langue, type.
    public static func header(id: String, yaml: String) -> Entry? {
        var v: [String: String] = [:]
        for line in yaml.split(separator: "\n", omittingEmptySubsequences: true).prefix(40) {
            guard let c = line.first, c.isLetter, let colon = line.firstIndex(of: ":") else { continue }
            let k = String(line[..<colon])
            guard ["id", "name", "description", "language", "type"].contains(k), v[k] == nil else { continue }
            var value = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
            if let hash = value.range(of: " #") { value = String(value[..<hash.lowerBound]).trimmingCharacters(in: .whitespaces) }
            if value.count >= 2, let f = value.first, f == "\"" || f == "'", value.last == f { value = String(value.dropFirst().dropLast()) }
            v[k] = value.replacingOccurrences(of: "\\\"", with: "\"")
        }
        guard let name = v["name"], let type = v["type"] else { return nil }
        return Entry(id: v["id"] ?? id, name: name, description: v["description"] ?? "", language: v["language"] ?? "", type: type)
    }

    /// Tous les sites (publics d'abord : ceux qu'on peut brancher sans compte), triés : la langue voulue, puis par nom.
    public static func load(preferredLanguage: String = "fr", session: URLSession = .shared,
                            progress: (@Sendable (Double) -> Void)? = nil) async throws -> [Entry] {
        var req = URLRequest(url: listURL)
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        let (data, resp) = try await session.data(for: req)
        guard (resp as? HTTPURLResponse)?.statusCode ?? 200 < 400,
              let list = try JSONSerialization.jsonObject(with: data) as? [[String: Any]] else {
            throw URLError(.badServerResponse)
        }
        let files: [(String, URL)] = list.compactMap { f in
            guard let n = f["name"] as? String, n.hasSuffix(".yml"), let u = (f["download_url"] as? String).flatMap(URL.init) else { return nil }
            return (String(n.dropLast(4)), u)
        }
        var out: [Entry] = []
        var done = 0
        // en-têtes seulement (les premiers Ko), quelques-uns à la fois
        try await withThrowingTaskGroup(of: Entry?.self) { group in
            var it = files.makeIterator()
            func next() {
                guard let (id, url) = it.next() else { return }
                group.addTask {
                    var r = URLRequest(url: url)
                    r.setValue("bytes=0-3071", forHTTPHeaderField: "Range")
                    guard let (d, _) = try? await session.data(for: r) else { return nil }
                    return header(id: id, yaml: String(decoding: d, as: UTF8.self))
                }
            }
            for _ in 0..<16 { next() }
            while let e = try await group.next() {
                done += 1
                progress?(Double(done) / Double(max(1, files.count)))
                if let e { out.append(e) }
                next()
            }
        }
        return sort(out, preferredLanguage: preferredLanguage)
    }

    public static func sort(_ list: [Entry], preferredLanguage: String) -> [Entry] {
        let lang = preferredLanguage.lowercased()
        return list.sorted { a, b in
            let la = a.language.lowercased().hasPrefix(lang), lb = b.language.lowercased().hasPrefix(lang)
            if la != lb { return la }
            return a.name.localizedCaseInsensitiveCompare(b.name) == .orderedAscending
        }
    }

    /// Filtre de la recherche : nom, description, nom de la définition, langue.
    public static func filter(_ list: [Entry], _ query: String) -> [Entry] {
        let q = query.trimmingCharacters(in: .whitespaces).folding(options: [.caseInsensitive, .diacriticInsensitive], locale: nil)
        guard !q.isEmpty else { return list }
        return list.filter { e in
            [e.name, e.id, e.description, e.language].contains {
                $0.folding(options: [.caseInsensitive, .diacriticInsensitive], locale: nil).contains(q)
            }
        }
    }
}
