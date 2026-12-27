import Foundation
import Network

/// Le serveur que l'iPhone ouvre dans Safari : pages de la web app, API, vidéos.
///
/// Il écoute sur un port FIXE et s'annonce par Bonjour : pour iOS, une autre adresse (port ou nom) est un autre site,
/// et le cookie d'appairage ne la suivrait pas. Une connexion par requête (« Connection: close »), comme le serveur du cast.
public final class PhoneServer: @unchecked Sendable {
    public static let defaultPort: UInt16 = 47600

    public struct Request: Sendable {
        public var method: String
        public var path: String
        public var query: [String: String]
        public var headers: [String: String]
        public var remoteHost: String
        public func header(_ name: String) -> String? { headers[name.lowercased()] }
        /// Le jeton d'appareil présenté en cookie.
        public var deviceToken: String? { PhonePairing.token(fromCookieHeader: header("cookie")) }
    }

    public enum Response: Sendable {
        case data(status: Int, mime: String, body: Data, headers: [String: String] = [:])
        /// Un fichier servi par plages d'octets (lecteur vidéo de Safari).
        case file(URL, mime: String)
        case redirect(String, headers: [String: String] = [:])

        public static func html(_ s: String, status: Int = 200, headers: [String: String] = [:]) -> Response {
            .data(status: status, mime: "text/html; charset=utf-8", body: Data(s.utf8), headers: headers)
        }
        public static func json(_ s: String, status: Int = 200) -> Response {
            .data(status: status, mime: "application/json", body: Data(s.utf8))
        }
        public static let notFound = Response.data(status: 404, mime: "text/plain; charset=utf-8", body: Data("Introuvable".utf8))
    }

    public enum StartError: LocalizedError {
        case portBusy(UInt16), failed(String)
        public var errorDescription: String? {
            switch self {
            case .portBusy(let p): return "Le port \(p) est déjà pris par une autre app : l'iPhone ne peut pas joindre Strapontin."
            case .failed(let s): return "Le serveur pour l'iPhone n'a pas pu démarrer : \(s)"
            }
        }
    }

    private let queue = DispatchQueue(label: "strapontin.phone.server", attributes: .concurrent)
    private var listener: NWListener?
    private let handler: @Sendable (Request) -> Response
    public private(set) var port: UInt16 = 0
    /// Appelé si l'écoute tombe après le démarrage (réseau coupé, port repris…).
    public var onFailure: (@Sendable (String) -> Void)?

    public init(handler: @escaping @Sendable (Request) -> Response) {
        self.handler = handler
    }

    public var isRunning: Bool { listener != nil }

    /// Démarre sur `port` (fixe) et s'annonce par Bonjour sous `serviceName`.
    public func start(port: UInt16 = PhoneServer.defaultPort, serviceName: String = "Strapontin") throws {
        guard listener == nil else { return }
        let params = NWParameters.tcp
        params.allowLocalEndpointReuse = true
        guard let p = NWEndpoint.Port(rawValue: port) else { throw StartError.failed("port \(port) invalide") }
        let l: NWListener
        do { l = try NWListener(using: params, on: p) } catch { throw StartError.failed(error.localizedDescription) }
        l.service = NWListener.Service(name: serviceName, type: "_http._tcp")
        let ready = DispatchSemaphore(value: 0)
        final class Box: @unchecked Sendable { var error: NWError?; var signaled = false }
        let box = Box()
        l.stateUpdateHandler = { [weak self] state in
            switch state {
            case .ready:
                if !box.signaled { box.signaled = true; ready.signal() }
            case .failed(let e):
                if !box.signaled { box.error = e; box.signaled = true; ready.signal() } else { self?.onFailure?(e.localizedDescription) }
            default: break
            }
        }
        l.newConnectionHandler = { [weak self] c in self?.accept(c) }
        l.start(queue: queue)
        _ = ready.wait(timeout: .now() + 5)
        if let e = box.error {
            l.cancel()
            if case .posix(let code) = e, code == .EADDRINUSE { throw StartError.portBusy(port) }
            throw StartError.failed(e.localizedDescription)
        }
        self.port = l.port?.rawValue ?? port
        listener = l
    }

    public func stop() {
        listener?.cancel()
        listener = nil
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
                self.handle(c, head: String(decoding: buf[..<end.lowerBound], as: UTF8.self))
                return
            }
            if done || error != nil || buf.count > 65536 { c.cancel(); return }
            self.readHead(c, buffer: buf)
        }
    }

    static func parse(head: String, remoteHost: String) -> Request? {
        var lines = head.components(separatedBy: "\r\n")
        guard !lines.isEmpty else { return nil }
        let first = lines.removeFirst().split(separator: " ")
        guard first.count >= 2 else { return nil }
        var headers: [String: String] = [:]
        for l in lines {
            guard let i = l.firstIndex(of: ":") else { continue }
            headers[l[..<i].lowercased().trimmingCharacters(in: .whitespaces)] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces)
        }
        let raw = String(first[1])
        let comps = URLComponents(string: raw)
        var query: [String: String] = [:]
        for item in comps?.queryItems ?? [] { query[item.name] = item.value ?? "" }
        let path = comps?.path ?? (raw.split(separator: "?").first.map(String.init) ?? raw)
        return Request(method: String(first[0]).uppercased(), path: path.isEmpty ? "/" : path, query: query,
                       headers: headers, remoteHost: remoteHost)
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
        guard let req = Self.parse(head: head, remoteHost: remoteHost(c)) else { c.cancel(); return }
        switch handler(req) {
        case .data(let status, let mime, let body, let extra):
            var h = extra
            h["Content-Type"] = mime
            h["Content-Length"] = "\(body.count)"
            h["Cache-Control"] = h["Cache-Control"] ?? "no-store"
            respond(c, status: Self.statusLine(status), headers: h, body: req.method == "HEAD" ? nil : body)
        case .redirect(let location, let extra):
            var h = extra
            h["Location"] = location
            h["Content-Length"] = "0"
            respond(c, status: Self.statusLine(302), headers: h, body: nil)
        case .file(let url, let mime):
            serveFile(c, req, url: url, mime: mime)
        }
    }

    static func statusLine(_ code: Int) -> String {
        switch code {
        case 200: return "200 OK"
        case 206: return "206 Partial Content"
        case 302: return "302 Found"
        case 400: return "400 Bad Request"
        case 401: return "401 Unauthorized"
        case 403: return "403 Forbidden"
        case 404: return "404 Not Found"
        case 416: return "416 Range Not Satisfiable"
        default: return "\(code) Error"
        }
    }

    private func serveFile(_ c: NWConnection, _ req: Request, url: URL, mime: String) {
        guard let fh = try? FileHandle(forReadingFrom: url),
              let size = (try? FileManager.default.attributesOfItem(atPath: url.path)[.size] as? NSNumber)?.int64Value else {
            respond(c, status: Self.statusLine(404), headers: ["Content-Length": "0"], body: nil)
            return
        }
        var start: Int64 = 0, end: Int64 = size - 1
        var status = Self.statusLine(200)
        if let r = req.header("range") {
            guard let parsed = CastServer.parseRange(r, size: size) else {
                fh.closeFile()
                respond(c, status: Self.statusLine(416), headers: ["Content-Range": "bytes */\(size)", "Content-Length": "0"], body: nil)
                return
            }
            (start, end) = parsed
            status = Self.statusLine(206)
        }
        var headers = ["Content-Type": mime, "Accept-Ranges": "bytes", "Content-Length": "\(end - start + 1)"]
        if status.hasPrefix("206") { headers["Content-Range"] = "bytes \(start)-\(end)/\(size)" }
        sendHead(c, status: status, headers: headers) { [weak self] ok in
            guard ok, req.method != "HEAD", let self else { fh.closeFile(); c.cancel(); return }
            try? fh.seek(toOffset: UInt64(start))
            self.pump(c, fh: fh, remaining: end - start + 1)
        }
    }

    private func pump(_ c: NWConnection, fh: FileHandle, remaining: Int64) {
        guard remaining > 0 else {
            fh.closeFile()
            c.send(content: nil, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
            return
        }
        let chunk = fh.readData(ofLength: Int(min(remaining, 256 * 1024)))
        guard !chunk.isEmpty else { fh.closeFile(); c.cancel(); return }
        c.send(content: chunk, completion: .contentProcessed { [weak self] e in
            if e != nil { fh.closeFile(); c.cancel(); return }
            self?.pump(c, fh: fh, remaining: remaining - Int64(chunk.count))
        })
    }

    private func sendHead(_ c: NWConnection, status: String, headers: [String: String], then: @escaping (Bool) -> Void) {
        var h = "HTTP/1.1 \(status)\r\n"
        var all = headers
        all["Server"] = "Strapontin"
        all["Connection"] = "close"
        all["Date"] = CastServer.httpDate()
        for (k, v) in all.sorted(by: { $0.key < $1.key }) { h += "\(k): \(v)\r\n" }
        h += "\r\n"
        c.send(content: Data(h.utf8), completion: .contentProcessed { e in then(e == nil) })
    }

    private func respond(_ c: NWConnection, status: String, headers: [String: String], body: Data?) {
        sendHead(c, status: status, headers: headers) { ok in
            guard ok, let body, !body.isEmpty else {
                c.send(content: nil, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
                return
            }
            c.send(content: body, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
        }
    }
}
