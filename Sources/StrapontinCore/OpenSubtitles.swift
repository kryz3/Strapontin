import Foundation

/// Sous-titres en ligne (OpenSubtitles.com, API REST officielle, clé gratuite) : recherche par identifiant TMDb (film,
/// ou série + saison + épisode), sinon par titre ; téléchargement du fichier choisi.
public struct SubtitleResult: Identifiable, Hashable, Sendable {
    public var id: Int            // file_id
    public var language: String   // « fr », « en »…
    public var release: String
    public var downloads: Int
    public var hearingImpaired: Bool
    public var machineTranslated: Bool
    /// Envoyé pour exactement ce fichier (même empreinte) : calé d'office.
    public var hashMatch: Bool = false
    /// Ressemblance du nom de release avec celui de la vidéo (voir `ReleaseSimilarity`).
    public var similarity: Double = 0
    /// Cadence de la vidéo pour laquelle il a été fait (images/s), si l'API la donne.
    public var fps: Double? = nil
}

public final class OpenSubtitlesClient: @unchecked Sendable {
    let apiKey: String
    let userAgent: String
    let session: URLSession
    /// Jeton de connexion (compte OpenSubtitles) : sans lui, 5 téléchargements par jour ; avec, ceux du compte (20 en
    /// gratuit).
    public var token: String?
    static let base = "https://api.opensubtitles.com/api/v1"

    public init(apiKey: String, userAgent: String = "Strapontin v0.1", token: String? = nil, session: URLSession = .shared) {
        self.apiKey = apiKey; self.userAgent = userAgent; self.token = token; self.session = session
    }

    private func request(_ url: URL, method: String = "GET", body: Data? = nil) -> URLRequest {
        var r = URLRequest(url: url, timeoutInterval: 20)
        r.httpMethod = method
        r.setValue(apiKey, forHTTPHeaderField: "Api-Key")
        r.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        r.setValue("application/json", forHTTPHeaderField: "Accept")
        if let token, !token.isEmpty { r.setValue("Bearer " + token, forHTTPHeaderField: "Authorization") }
        if let body { r.httpBody = body; r.setValue("application/json", forHTTPHeaderField: "Content-Type") }
        return r
    }

    public enum Failure: Error, LocalizedError, Equatable {
        /// `resetAt` : quand le quota repart (si l'API le dit).
        case http(Int), quota(resetAt: Date?), noLink, login(String)
        public var errorDescription: String? {
            switch self {
            case .http(401), .http(403): return "clé ou connexion OpenSubtitles refusée"
            case .http(let c): return "OpenSubtitles répond \(c) (\(NetworkReason.http(c)))"
            case .quota(let d):
                guard let d else { return "quota OpenSubtitles atteint pour aujourd'hui" }
                let f = DateFormatter(); f.dateFormat = "HH:mm"
                return "quota OpenSubtitles atteint pour aujourd'hui — reprise à " + f.string(from: d)
            case .noLink: return "OpenSubtitles n'a pas donné de fichier"
            case .login(let m): return m
            }
        }
    }

    /// Connexion à un compte (POST /login) : le jeton, et le nombre de téléchargements permis par jour.
    public func login(username: String, password: String) async throws -> (token: String, allowed: Int?) {
        let body = try JSONSerialization.data(withJSONObject: ["username": username, "password": password])
        var r = request(URL(string: Self.base + "/login")!, method: "POST", body: body)
        r.setValue(nil, forHTTPHeaderField: "Authorization")
        let (d, resp) = try await session.data(for: r)
        let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
        let j = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any]
        if code == 401 || code == 400 { throw Failure.login("identifiant ou mot de passe OpenSubtitles refusé") }
        if code == 429 { throw Failure.login("trop de connexions d'affilée, réessaie dans une minute") }
        guard code == 200, let token = j?["token"] as? String, !token.isEmpty else {
            throw Failure.login((j?["message"] as? String) ?? "connexion impossible (\(code))")
        }
        let user = j?["user"] as? [String: Any]
        return (token, (user?["allowed_downloads"] as? Int) ?? (user?["allowed_downloads"] as? String).flatMap { Int($0) })
    }

    /// Réponse de /download (réussie ou quota atteint) : lien, nom, téléchargements restants, remise à zéro.
    public struct DownloadInfo: Equatable, Sendable {
        public var link: URL?
        public var fileName: String?
        public var remaining: Int?
        public var resetAt: Date?
        public var message: String?
    }

    public static func parseDownload(_ data: Data) -> DownloadInfo {
        let j = ((try? JSONSerialization.jsonObject(with: data)) as? [String: Any]) ?? [:]
        func int(_ v: Any?) -> Int? { (v as? Int) ?? (v as? String).flatMap { Int($0) } }
        var reset: Date?
        if let s = j["reset_time_utc"] as? String {
            let f = ISO8601DateFormatter()
            f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
            reset = f.date(from: s) ?? ISO8601DateFormatter().date(from: s)
        }
        return DownloadInfo(link: (j["link"] as? String).flatMap(URL.init), fileName: j["file_name"] as? String,
                            remaining: int(j["remaining"]), resetAt: reset, message: j["message"] as? String)
    }

    /// Recherche : `tmdbId` pour un film, `parentTmdbId` + saison + épisode pour un épisode, sinon `query`.
    public func search(tmdbId: Int? = nil, parentTmdbId: Int? = nil, season: Int? = nil, episode: Int? = nil,
                       query: String? = nil, videoNames: [String] = [], languages: [String]) async throws -> [SubtitleResult] {
        var c = URLComponents(string: Self.base + "/subtitles")!
        var items = [URLQueryItem(name: "languages", value: languages.joined(separator: ","))]
        if let p = parentTmdbId {
            items.append(.init(name: "parent_tmdb_id", value: String(p)))
            if let s = season { items.append(.init(name: "season_number", value: String(s))) }
            if let e = episode { items.append(.init(name: "episode_number", value: String(e))) }
        } else if let t = tmdbId {
            items.append(.init(name: "tmdb_id", value: String(t)))
        } else if let q = query {
            items.append(.init(name: "query", value: q))
        }
        c.queryItems = items.sorted { $0.name < $1.name }   // l'API préfère les paramètres triés (cache)
        let (d, resp) = try await session.data(for: request(c.url!))
        if let code = (resp as? HTTPURLResponse)?.statusCode, code != 200 { throw Failure.http(code) }
        return Self.rank(Self.parseSearch(d), languages: languages, videoNames: videoNames)
    }

    /// Recherche par empreinte du fichier seule (voir `OpenSubtitlesHash`) : les sous-titres envoyés pour ce fichier
    /// précis. Faite à part de la recherche par titre, pour ne rien perdre si aucun ne correspond.
    public func search(moviehash: String, languages: [String]) async throws -> [SubtitleResult] {
        var c = URLComponents(string: Self.base + "/subtitles")!
        c.queryItems = [URLQueryItem(name: "languages", value: languages.joined(separator: ",")),
                        URLQueryItem(name: "moviehash", value: moviehash)].sorted { $0.name < $1.name }
        let (d, resp) = try await session.data(for: request(c.url!))
        if let code = (resp as? HTTPURLResponse)?.statusCode, code != 200 { throw Failure.http(code) }
        return Self.parseSearch(d, hashSearch: true)
    }

    /// Les résultats par titre, enrichis de ceux trouvés par empreinte (marqués), puis triés.
    public static func merge(_ main: [SubtitleResult], hashed: [SubtitleResult], languages: [String],
                             videoNames: [String] = [], videoFps: Double? = nil) -> [SubtitleResult] {
        let matched = Set(hashed.filter(\.hashMatch).map(\.id))
        var all = main.map { r -> SubtitleResult in var r = r; if matched.contains(r.id) { r.hashMatch = true }; return r }
        let known = Set(all.map(\.id))
        all += hashed.filter { $0.hashMatch && !known.contains($0.id) }
        return rank(all, languages: languages, videoNames: videoNames, videoFps: videoFps)
    }

    /// Le fichier choisi : son contenu (SRT le plus souvent), son nom, et les téléchargements qui restent aujourd'hui.
    public func download(fileId: Int) async throws -> (data: Data, fileName: String, remaining: Int?, resetAt: Date?) {
        let body = try JSONSerialization.data(withJSONObject: ["file_id": fileId])
        let (d, resp) = try await session.data(for: request(URL(string: Self.base + "/download")!, method: "POST", body: body))
        let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
        let info = Self.parseDownload(d)
        if code == 406 || (code == 200 && info.link == nil && info.remaining.map { $0 <= 0 } == true) {
            throw Failure.quota(resetAt: info.resetAt)
        }
        if code != 200 { throw Failure.http(code) }
        guard let link = info.link else { throw Failure.noLink }
        let (file, _) = try await session.data(from: link)
        return (file, info.fileName ?? "\(fileId).srt", info.remaining, info.resetAt)
    }

    /// `hashSearch` : réponse d'une recherche par empreinte ; un résultat compte comme « fait pour ce fichier » sauf si
    /// l'API dit le contraire (`moviehash_match` à false).
    public static func parseSearch(_ data: Data, hashSearch: Bool = false) -> [SubtitleResult] {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let list = root["data"] as? [[String: Any]] else { return [] }
        return list.compactMap { item in
            guard let a = item["attributes"] as? [String: Any],
                  let file = (a["files"] as? [[String: Any]])?.first, let id = file["file_id"] as? Int else { return nil }
            return SubtitleResult(id: id, language: (a["language"] as? String) ?? "?",
                                  release: (a["release"] as? String) ?? (file["file_name"] as? String) ?? "",
                                  downloads: (a["download_count"] as? Int) ?? 0,
                                  hearingImpaired: (a["hearing_impaired"] as? Bool) ?? false,
                                  machineTranslated: ((a["machine_translated"] as? Bool) ?? false) || ((a["ai_translated"] as? Bool) ?? false),
                                  hashMatch: (a["moviehash_match"] as? Bool) ?? hashSearch,
                                  fps: (a["fps"] as? Double).flatMap { $0 > 1 ? $0 : nil })
        }
    }

    /// Langue préférée d'abord, puis ceux faits pour ce fichier (empreinte), puis traductions humaines, puis ceux faits
    /// pour la même cadence que la vidéo (rien à étirer), puis la release la plus proche, puis les plus téléchargés.
    public static func rank(_ list: [SubtitleResult], languages: [String], videoNames: [String] = [],
                            videoFps: Double? = nil) -> [SubtitleResult] {
        func sameFps(_ r: SubtitleResult) -> Bool {
            guard let v = videoFps, let f = r.fps else { return false }
            return SubtitleAligner.ratio(subtitleFps: f, videoFps: v) == 1
        }
        let scored = list.map { r -> SubtitleResult in
            var r = r
            r.similarity = ReleaseSimilarity.score(subtitle: r.release, videos: videoNames)
            return r
        }
        return scored.sorted { a, b in
            let la = languages.firstIndex(of: a.language) ?? Int.max, lb = languages.firstIndex(of: b.language) ?? Int.max
            if la != lb { return la < lb }
            if a.hashMatch != b.hashMatch { return a.hashMatch }
            if a.machineTranslated != b.machineTranslated { return !a.machineTranslated }
            if sameFps(a) != sameFps(b) { return sameFps(a) }
            // par paliers entiers : les petites différences laissent le dernier mot aux téléchargements
            let sa = a.similarity.rounded(.down), sb = b.similarity.rounded(.down)
            if sa != sb { return sa > sb }
            return a.downloads > b.downloads
        }
    }
}
