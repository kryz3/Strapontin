import Foundation
import Network

/// DNS de secours chiffré (DNS-over-HTTPS) : seulement quand le DNS du système ne trouve pas un site — souvent un
/// blocage du fournisseur d'accès. On demande l'adresse à Cloudflare (1.1.1.1) puis Google (8.8.8.8), joints par leur
/// adresse IP (rien à résoudre), puis on se connecte à cette adresse en présentant le vrai nom du site : le certificat
/// est vérifié pour ce nom, comme d'habitude.
public enum SecureDNS {
    /// Résolveurs essayés dans l'ordre (vérifiés depuis la France : les deux répondent ; Quad9 n'a pas d'API JSON joignable).
    static let resolvers: [(name: String, url: String)] = [
        ("Cloudflare", "https://1.1.1.1/dns-query?type=A&name="),
        ("Google", "https://8.8.8.8/resolve?type=A&name="),
    ]

    private static let lock = NSLock()
    nonisolated(unsafe) private static var cache: [String: (ip: String, by: String, date: Date)] = [:]
    /// Prévenu quand un site n'a été joint que grâce au DNS de secours (hôte, résolveur).
    nonisolated(unsafe) public static var onUsed: (@Sendable (String, String) -> Void)?
    nonisolated(unsafe) private static var announced = Set<String>()

    /// Copie d'essai seulement : ces hôtes font comme si le DNS du système ne les trouvait pas (blocage simulé).
    nonisolated(unsafe) public static var simulatedBlocked: Set<String> = []

        /// Hôtes joints par le DNS de secours (affichés sur les sources).
    public static var usedHosts: [String: String] {
        lock.lock(); defer { lock.unlock() }
        return cache.mapValues(\.by)
    }

    /// Ni le DNS du système ni celui de secours ne trouvent le nom : ce n'est pas un blocage, le domaine est mort.
    public static let deadDomain = "nom de domaine introuvable, même avec le DNS de secours (Cloudflare, Google) : le domaine n'existe plus ou n'est plus en service ; cherche la nouvelle adresse du site"

    /// Le DNS du système n'a pas trouvé le nom (et non : pas de réseau, délai…).
    public static func isLookupFailure(_ error: Error) -> Bool {
        guard let e = error as? URLError else { return false }
        return e.code == .cannotFindHost || e.code == .dnsLookupFailed
    }

    /// L'adresse IPv4 de `host` selon un résolveur DoH, et lequel.
    public static func resolve(_ host: String, session: URLSession = .shared) async -> (ip: String, by: String)? {
        lock.lock()
        if let c = cache[host], -c.date.timeIntervalSinceNow < 600 { lock.unlock(); return (c.ip, c.by) }
        lock.unlock()
        for r in resolvers {
            guard let url = URL(string: r.url + (host.addingPercentEncoding(withAllowedCharacters: .urlHostAllowed) ?? host)) else { continue }
            var req = URLRequest(url: url, timeoutInterval: 6)
            req.setValue("application/dns-json", forHTTPHeaderField: "Accept")
            guard let (data, _) = try? await session.data(for: req),
                  let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let answers = json["Answer"] as? [[String: Any]],
                  let ip = answers.first(where: { ($0["type"] as? Int) == 1 })?["data"] as? String else { continue }
            lock.lock(); cache[host] = (ip, r.name, Date()); lock.unlock()
            return (ip, r.name)
        }
        return nil
    }

    /// `req` envoyée à l'adresse trouvée par le DNS de secours (HTTPS, nom du site vérifié). Suit 3 redirections.
    public static func send(_ req: URLRequest, timeout: TimeInterval = 20) async throws -> (Data, HTTPURLResponse) {
        var req = req
        for _ in 0..<4 {
            guard let url = req.url, let host = url.host else { throw URLError(.badURL) }
            guard let found = await resolve(host) else { throw URLError(.cannotFindHost) }
            let (data, resp) = try await HTTP1.exchange(req, ip: found.ip, timeout: timeout)
            lock.lock(); let first = announced.insert(host).inserted; lock.unlock()
            if first { onUsed?(host, found.by) }
            if [301, 302, 303, 307, 308].contains(resp.statusCode),
               let loc = resp.value(forHTTPHeaderField: "Location"), let next = URL(string: loc, relativeTo: url)?.absoluteURL {
                var r2 = URLRequest(url: next)
                r2.allHTTPHeaderFields = req.allHTTPHeaderFields
                if resp.statusCode == 307 || resp.statusCode == 308 { r2.httpMethod = req.httpMethod; r2.httpBody = req.httpBody }
                req = r2
                continue
            }
            return (data, resp)
        }
        throw URLError(.httpTooManyRedirects)
    }
}

/// Un échange HTTP/1.1 minimal sur une connexion à une adresse IP donnée, TLS avec le vrai nom du site (SNI + certificat).
enum HTTP1 {
    static func exchange(_ req: URLRequest, ip: String, timeout: TimeInterval) async throws -> (Data, HTTPURLResponse) {
        guard let url = req.url, let host = url.host else { throw URLError(.badURL) }
        let https = url.scheme?.lowercased() != "http"
        let port = UInt16(url.port ?? (https ? 443 : 80))
        let params: NWParameters
        if https {
            let tls = NWProtocolTLS.Options()
            sec_protocol_options_set_tls_server_name(tls.securityProtocolOptions, host)
            sec_protocol_options_add_tls_application_protocol(tls.securityProtocolOptions, "http/1.1")
            params = NWParameters(tls: tls, tcp: .init())
        } else {
            params = .tcp
        }
        var path = url.path.isEmpty ? "/" : url.path
        if let q = url.query { path += "?" + q }
        var head = "\(req.httpMethod ?? "GET") \(path) HTTP/1.1\r\nHost: \(host)\r\n"
        for (k, v) in req.allHTTPHeaderFields ?? [:] where !["host", "connection", "accept-encoding", "content-length"].contains(k.lowercased()) {
            head += "\(k): \(v)\r\n"
        }
        if req.value(forHTTPHeaderField: "User-Agent") == nil { head += "User-Agent: \(SiteAccess.plainAgent)\r\n" }
        head += "Accept-Encoding: identity\r\nConnection: close\r\n"
        if let b = req.httpBody { head += "Content-Length: \(b.count)\r\n" }
        head += "\r\n"
        var payload = Data(head.utf8)
        if let b = req.httpBody { payload.append(b) }

        let raw = try await transfer(payload, to: NWEndpoint.Host(ip), port: NWEndpoint.Port(rawValue: port)!, params: params, timeout: timeout)
        return try parse(raw, url: url)
    }

    private static func transfer(_ payload: Data, to host: NWEndpoint.Host, port: NWEndpoint.Port, params: NWParameters,
                                 timeout: TimeInterval) async throws -> Data {
        let conn = NWConnection(host: host, port: port, using: params)
        let queue = DispatchQueue(label: "strapontin.securedns")
        return try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Data, Error>) in
            let lock = NSLock()
            var done = false
            var buffer = Data()
            func finish(_ r: Result<Data, Error>) {
                lock.lock(); defer { lock.unlock() }
                guard !done else { return }
                done = true
                conn.cancel()
                cont.resume(with: r)
            }
            func receive() {
                conn.receive(minimumIncompleteLength: 1, maximumLength: 1 << 16) { data, _, complete, error in
                    if let data { buffer.append(data) }
                    if complete { finish(.success(buffer)); return }
                    if let error {
                        // fin de connexion après la réponse : ce qu'on a suffit
                        buffer.isEmpty ? finish(.failure(error)) : finish(.success(buffer))
                        return
                    }
                    receive()
                }
            }
            conn.stateUpdateHandler = { state in
                switch state {
                case .ready:
                    conn.send(content: payload, completion: .contentProcessed { e in
                        if let e { finish(.failure(e)) } else { receive() }
                    })
                case .failed(let e): finish(.failure(URLError(.secureConnectionFailed, userInfo: [NSUnderlyingErrorKey: e])))
                case .waiting(let e):
                    if case .tls = e { finish(.failure(URLError(.serverCertificateUntrusted))) }
                default: break
                }
            }
            conn.start(queue: queue)
            queue.asyncAfter(deadline: .now() + timeout) { finish(.failure(URLError(.timedOut))) }
        }
    }

    static func parse(_ raw: Data, url: URL) throws -> (Data, HTTPURLResponse) {
        guard let sep = raw.range(of: Data("\r\n\r\n".utf8)) else { throw URLError(.cannotParseResponse) }
        let head = String(decoding: raw[..<sep.lowerBound], as: UTF8.self)
        var body = Data(raw[sep.upperBound...])
        var lines = head.components(separatedBy: "\r\n")
        let status = lines.removeFirst().split(separator: " ")
        guard status.count >= 2, let code = Int(status[1]) else { throw URLError(.cannotParseResponse) }
        var fields: [String: String] = [:]
        for l in lines {
            guard let c = l.firstIndex(of: ":") else { continue }
            fields[String(l[..<c]).trimmingCharacters(in: .whitespaces)] = String(l[l.index(after: c)...]).trimmingCharacters(in: .whitespaces)
        }
        if fields.first(where: { $0.key.lowercased() == "transfer-encoding" })?.value.lowercased().contains("chunked") == true {
            body = dechunk(body)
        }
        guard let resp = HTTPURLResponse(url: url, statusCode: code, httpVersion: "HTTP/1.1", headerFields: fields) else {
            throw URLError(.cannotParseResponse)
        }
        return (body, resp)
    }

    static func dechunk(_ d: Data) -> Data {
        var out = Data(), i = d.startIndex
        while i < d.endIndex {
            guard let eol = d[i...].range(of: Data("\r\n".utf8)) else { break }
            let sizeLine = String(decoding: d[i..<eol.lowerBound], as: UTF8.self).split(separator: ";").first ?? ""
            guard let size = Int(sizeLine.trimmingCharacters(in: .whitespaces), radix: 16), size > 0 else { break }
            let start = eol.upperBound
            let end = d.index(start, offsetBy: size, limitedBy: d.endIndex) ?? d.endIndex
            out.append(d[start..<end])
            i = d.index(end, offsetBy: 2, limitedBy: d.endIndex) ?? d.endIndex
        }
        return out
    }
}
