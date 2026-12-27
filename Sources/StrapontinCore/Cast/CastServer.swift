import Foundation
import Network

/// Où un producteur de flux écrit (relais IPTV, conversion) : chaque bloc part vers la télé, au rythme où elle lit.
public protocol StreamSink: Sendable {
    /// Envoie un bloc ; lève une erreur quand la télé a raccroché (le producteur s'arrête alors).
    func write(_ data: Data) async throws
}

/// Ce que le serveur du Mac propose à la télé, à une adresse à usage unique.
public enum CastResource: Sendable {
    /// Un fichier, servi par plages d'octets.
    case file(URL, mime: String, captions: URL? = nil)
    /// Un flux produit à la demande (relais, conversion). `exclusive` : une nouvelle requête arrête la précédente
    /// (un abonnement IPTV ne permet souvent qu'une connexion à la fois).
    case stream(mime: String, exclusive: Bool, captions: URL? = nil,
                produce: @Sendable (_ sink: StreamSink, _ request: CastServer.Request) async throws -> Void)
    /// Un petit contenu en mémoire (sous-titres SRT).
    case data(Data, mime: String)
}

/// Le petit serveur HTTP du Mac que la télé vient lire : plages d'octets, en-têtes DLNA (contentFeatures,
/// transferMode, CaptionInfo.sec de Samsung), adresses imprévisibles et, si on la connaît, seule la télé est servie.
public final class CastServer: @unchecked Sendable {
    public struct Request: Sendable {
        public var method: String
        public var path: String
        public var headers: [String: String]
        public var remoteHost: String
        public func header(_ name: String) -> String? { headers[name.lowercased()] }
    }

    /// Ce que le serveur a vu (pour l'état « la télé est venue chercher la vidéo », et le journal d'essai).
    public enum Event: Sendable { case fetched(path: String, from: String, method: String, range: String?), refused(from: String) }

    private let queue = DispatchQueue(label: "strapontin.cast.server")
    private var listener: NWListener?
    private let lock = NSLock()
    private var resources: [String: CastResource] = [:]
    private var running: [String: Task<Void, Never>] = [:]
    /// Seule cette adresse est servie (la télé) ; nil = toute adresse du réseau local.
    public var allowedHost: String? {
        get { lock.lock(); defer { lock.unlock() }; return _allowed }
        set { lock.lock(); _allowed = newValue; lock.unlock() }
    }
    private var _allowed: String?
    public var onEvent: (@Sendable (Event) -> Void)?
    public private(set) var port: UInt16 = 0
    /// Octets réellement envoyés par ressource, et quand pour la dernière fois : la preuve que la télé lit.
    private var traffic: [String: (bytes: Int64, last: Date)] = [:]

    func count(_ path: String, _ n: Int) {
        lock.lock()
        let t = traffic[path] ?? (0, Date())
        traffic[path] = (t.bytes + Int64(n), Date())
        lock.unlock()
    }

    /// Ce que la télé a tiré de `url` : octets, et date du dernier envoi (nil si rien encore).
    public func traffic(for url: URL) -> (bytes: Int64, last: Date?) {
        lock.lock(); defer { lock.unlock() }
        guard let t = traffic[Self.key(url)] else { return (0, nil) }
        return (t.bytes, t.last)
    }
    /// Adresse IP du Mac sur le réseau de la télé.
    public var hostAddress: String = "127.0.0.1"

    public init() {}

    /// Démarre (port choisi par le système, ou `port`).
    public func start(port: UInt16 = 0) throws {
        guard listener == nil else { return }
        let params = NWParameters.tcp
        params.allowLocalEndpointReuse = true
        let l = try NWListener(using: params, on: port == 0 ? .any : NWEndpoint.Port(rawValue: port)!)
        let ready = DispatchSemaphore(value: 0)
        var failure: Error?
        l.stateUpdateHandler = { state in
            switch state {
            case .ready: ready.signal()
            case .failed(let e): failure = e; ready.signal()
            default: break
            }
        }
        l.newConnectionHandler = { [weak self] c in self?.accept(c) }
        l.start(queue: queue)
        _ = ready.wait(timeout: .now() + 5)
        if let failure { throw failure }
        self.port = l.port?.rawValue ?? 0
        listener = l
    }

    public func stop() {
        listener?.cancel(); listener = nil
        lock.lock(); let tasks = running.values; running = [:]; resources = [:]; lock.unlock()
        tasks.forEach { $0.cancel() }
    }

    /// Publie une ressource ; renvoie son adresse pour la télé. `name` : la fin de l'adresse (« video.mkv »).
    public func publish(_ r: CastResource, name: String) -> URL {
        let token = Self.token()
        let safe = name.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "/?#"))) ?? "media"
        let path = "/cast/\(token)/\(safe)"
        lock.lock(); resources[path] = r; lock.unlock()
        var c = URLComponents()
        c.scheme = "http"; c.host = hostAddress.trimmingCharacters(in: .whitespaces); c.port = Int(port); c.percentEncodedPath = path
        return c.url ?? URL(string: "http://127.0.0.1:\(port)\(path)")!
    }

    /// Retire une ressource (et arrête ce qui la produit).
    public func unpublish(_ url: URL) {
        lock.lock()
        resources[Self.key(url)] = nil
        let t = running.removeValue(forKey: Self.key(url))
        lock.unlock()
        t?.cancel()
    }

    public func unpublishAll() {
        lock.lock(); let tasks = running.values; running = [:]; resources = [:]; lock.unlock()
        tasks.forEach { $0.cancel() }
    }

    /// Tout retirer sauf ces adresses (vidéos que la télé peut encore être en train de charger).
    public func unpublishAll(except keep: [URL]) {
        let keys = Set(keep.map(Self.key))
        lock.lock()
        let tasks = running.filter { !keys.contains($0.key) }.map(\.value)
        running = running.filter { keys.contains($0.key) }
        resources = resources.filter { keys.contains($0.key) }
        lock.unlock()
        tasks.forEach { $0.cancel() }
    }

    /// La clé d'une ressource : son chemin tel qu'il circule (encodé). `URL.path` le décode (« É » au lieu de « %C3%89 ») :
    /// avec lui, un titre accentué n'était ni retiré ni compté (bug trouvé par les séances automatiques du 20/12).
    static func key(_ url: URL) -> String {
        URLComponents(url: url, resolvingAgainstBaseURL: false)?.percentEncodedPath ?? url.path
    }

    static func token() -> String {
        var b = [UInt8](repeating: 0, count: 16)
        _ = SecRandomCopyBytes(kSecRandomDefault, b.count, &b)
        return b.map { String(format: "%02x", $0) }.joined()
    }

    // MARK: connexions

    private func accept(_ c: NWConnection) {
        c.start(queue: queue)
        readHead(c, buffer: Data())
    }

    private func readHead(_ c: NWConnection, buffer: Data) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 16384) { [weak self] data, _, done, error in
            guard let self else { c.cancel(); return }
            var buf = buffer
            if let data { buf.append(data) }
            if let end = buf.range(of: Data("\r\n\r\n".utf8)) {
                let head = String(decoding: buf[..<end.lowerBound], as: UTF8.self)
                self.handle(c, head: head)
                return
            }
            if done || error != nil || buf.count > 65536 { c.cancel(); return }
            self.readHead(c, buffer: buf)
        }
    }

    private func remoteHost(_ c: NWConnection) -> String {
        if case .hostPort(let h, _) = c.endpoint {
            var s = "\(h)"
            if let pct = s.firstIndex(of: "%") { s = String(s[..<pct]) }
            return s
        }
        return ""
    }

    private func handle(_ c: NWConnection, head: String) {
        var lines = head.components(separatedBy: "\r\n")
        let first = lines.removeFirst().split(separator: " ")
        guard first.count >= 2 else { c.cancel(); return }
        var headers: [String: String] = [:]
        for l in lines {
            guard let i = l.firstIndex(of: ":") else { continue }
            headers[l[..<i].lowercased().trimmingCharacters(in: .whitespaces)] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces)
        }
        let rawPath = String(first[1])
        let path = rawPath.split(separator: "?", maxSplits: 1).first.map(String.init) ?? rawPath
        let req = Request(method: String(first[0]).uppercased(), path: path, headers: headers, remoteHost: remoteHost(c))
        let peer = req.remoteHost
        if let allowed = allowedHost, peer != allowed, peer != "127.0.0.1", peer != "::1" {
            onEvent?(.refused(from: peer))
            respond(c, status: "403 Forbidden", headers: ["Content-Length": "0"], body: nil)
            return
        }
        lock.lock(); let res = resources[path]; lock.unlock()
        guard let res else {
            respond(c, status: "404 Not Found", headers: ["Content-Length": "0"], body: nil)
            return
        }
        onEvent?(.fetched(path: path, from: peer, method: req.method, range: req.header("range")))
        switch res {
        case .data(let d, let mime):
            respond(c, status: "200 OK", headers: ["Content-Type": mime, "Content-Length": "\(d.count)"],
                    body: req.method == "HEAD" ? nil : d)
        case .file(let url, let mime, let captions):
            serveFile(c, req, url: url, mime: mime, captions: captions)
        case .stream(let mime, let exclusive, let captions, let produce):
            serveStream(c, req, mime: mime, exclusive: exclusive, captions: captions, produce: produce)
        }
    }

    /// En-têtes DLNA : ce que la télé peut faire de la ressource.
    public static func dlnaFeatures(byteSeek: Bool, converted: Bool) -> String {
        // OP=01 : avance par octets ; FLAGS : flux continu (streaming), connexion en arrière-plan, DLNA 1.5
        let flags = byteSeek ? "01700000000000000000000000000000" : "01300000000000000000000000000000"
        return "DLNA.ORG_OP=\(byteSeek ? "01" : "00");DLNA.ORG_CI=\(converted ? 1 : 0);DLNA.ORG_FLAGS=\(flags)"
    }

    private func dlnaHeaders(_ req: Request, byteSeek: Bool, converted: Bool, captions: URL?) -> [String: String] {
        var h = ["transferMode.dlna.org": "Streaming", "contentFeatures.dlna.org": Self.dlnaFeatures(byteSeek: byteSeek, converted: converted)]
        if let captions { h["CaptionInfo.sec"] = captions.absoluteString }
        return h
    }

    private func serveFile(_ c: NWConnection, _ req: Request, url: URL, mime: String, captions: URL?) {
        guard let fh = try? FileHandle(forReadingFrom: url),
              let size = (try? FileManager.default.attributesOfItem(atPath: url.path)[.size] as? NSNumber)?.int64Value else {
            respond(c, status: "404 Not Found", headers: ["Content-Length": "0"], body: nil)
            return
        }
        var start: Int64 = 0, end: Int64 = size - 1
        var status = "200 OK"
        if let r = req.header("range"), let parsed = Self.parseRange(r, size: size) {
            (start, end) = parsed
            status = "206 Partial Content"
        } else if req.header("range") != nil {
            fh.closeFile()
            respond(c, status: "416 Range Not Satisfiable", headers: ["Content-Range": "bytes */\(size)", "Content-Length": "0"], body: nil)
            return
        }
        var headers = dlnaHeaders(req, byteSeek: true, converted: false, captions: captions)
        headers["Content-Type"] = mime
        headers["Accept-Ranges"] = "bytes"
        headers["Content-Length"] = "\(end - start + 1)"
        if status.hasPrefix("206") { headers["Content-Range"] = "bytes \(start)-\(end)/\(size)" }
        sendHead(c, status: status, headers: headers) { [weak self] ok in
            guard ok, req.method != "HEAD", let self else { fh.closeFile(); if req.method == "HEAD" { c.cancel() }; return }
            try? fh.seek(toOffset: UInt64(start))
            self.pump(c, fh: fh, remaining: end - start + 1, path: req.path)
        }
    }

    private func pump(_ c: NWConnection, fh: FileHandle, remaining: Int64, path: String) {
        guard remaining > 0 else { fh.closeFile(); c.send(content: nil, isComplete: true, completion: .contentProcessed { _ in c.cancel() }); return }
        let chunk = fh.readData(ofLength: Int(min(remaining, 256 * 1024)))
        guard !chunk.isEmpty else { fh.closeFile(); c.cancel(); return }
        c.send(content: chunk, completion: .contentProcessed { [weak self] e in
            if e != nil { fh.closeFile(); c.cancel(); return }
            self?.count(path, chunk.count)
            self?.pump(c, fh: fh, remaining: remaining - Int64(chunk.count), path: path)
        })
    }

    private func serveStream(_ c: NWConnection, _ req: Request, mime: String, exclusive: Bool, captions: URL?,
                             produce: @escaping @Sendable (StreamSink, Request) async throws -> Void) {
        var headers = dlnaHeaders(req, byteSeek: false, converted: true, captions: captions)
        headers["Content-Type"] = mime
        headers["Accept-Ranges"] = "none"
        // une plage plus loin que le début : un flux ne se coupe pas par octets
        if let r = req.header("range"), !r.replacingOccurrences(of: " ", with: "").hasPrefix("bytes=0-") {
            respond(c, status: "416 Range Not Satisfiable", headers: ["Content-Length": "0"], body: nil)
            return
        }
        guard req.method == "GET" else {
            sendHead(c, status: "200 OK", headers: headers) { _ in c.cancel() }
            return
        }
        sendHead(c, status: "200 OK", headers: headers) { [weak self] ok in
            guard ok, let self else { c.cancel(); return }
            let sink = ConnectionSink(c) { [weak self] n in self?.count(req.path, n) }
            let path = req.path
            let task = Task {
                do { try await produce(sink, req) } catch {}
                c.send(content: nil, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
            }
            self.lock.lock()
            let previous = exclusive ? self.running[path] : nil
            self.running[path] = task
            self.lock.unlock()
            previous?.cancel()
        }
    }

    private func sendHead(_ c: NWConnection, status: String, headers: [String: String], then: @escaping (Bool) -> Void) {
        var h = "HTTP/1.1 \(status)\r\n"
        var all = headers
        all["Server"] = "Strapontin/1 UPnP/1.0 DLNADOC/1.50"
        all["Connection"] = "close"
        all["Date"] = Self.httpDate()
        for (k, v) in all.sorted(by: { $0.key < $1.key }) { h += "\(k): \(v)\r\n" }
        h += "\r\n"
        c.send(content: Data(h.utf8), completion: .contentProcessed { e in then(e == nil) })
    }

    private func respond(_ c: NWConnection, status: String, headers: [String: String], body: Data?) {
        sendHead(c, status: status, headers: headers) { ok in
            guard ok, let body, !body.isEmpty else { c.cancel(); return }
            c.send(content: body, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
        }
    }

    static func httpDate() -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX"); f.timeZone = TimeZone(identifier: "GMT")
        f.dateFormat = "EEE, dd MMM yyyy HH:mm:ss 'GMT'"
        return f.string(from: Date())
    }

    /// « bytes=100-199 », « bytes=100- », « bytes=-500 » → (début, fin) compris ; nil si hors du fichier.
    static func parseRange(_ s: String, size: Int64) -> (Int64, Int64)? {
        guard size > 0, let eq = s.firstIndex(of: "=") else { return nil }
        let spec = s[s.index(after: eq)...].split(separator: ",").first.map(String.init)?.trimmingCharacters(in: .whitespaces) ?? ""
        let parts = spec.split(separator: "-", omittingEmptySubsequences: false).map(String.init)
        guard parts.count == 2 else { return nil }
        if parts[0].isEmpty, let n = Int64(parts[1]), n > 0 { return (max(0, size - n), size - 1) }
        guard let a = Int64(parts[0]), a < size else { return nil }
        let b = Int64(parts[1]).map { min($0, size - 1) } ?? size - 1
        return b >= a ? (a, b) : nil
    }
}

private struct ConnectionSink: StreamSink, @unchecked Sendable {
    let c: NWConnection
    let sent: (Int) -> Void
    init(_ c: NWConnection, sent: @escaping (Int) -> Void) { self.c = c; self.sent = sent }
    struct Closed: Error {}
    func write(_ data: Data) async throws {
        try Task.checkCancellation()
        try await withCheckedThrowingContinuation { (k: CheckedContinuation<Void, Error>) in
            c.send(content: data, completion: .contentProcessed { e in
                if e != nil { k.resume(throwing: Closed()) } else { sent(data.count); k.resume() }
            })
        }
    }
}
