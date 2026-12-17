import Foundation

/// La vraie télécommande d'un téléviseur Samsung (2016+) par son API WebSocket (comme samsungtvws, MIT) :
/// wss://télé:8002/api/v2/channels/samsung.remote.control. La première fois, la télé affiche « Autoriser » ;
/// elle renvoie alors un jeton, gardé dans un fichier que seul l'utilisateur peut lire.
/// Non vérifié sur une vraie télé pendant le développement (aucune Samsung joignable) : à confirmer chez soi.
public final class SamsungRemote: NSObject, URLSessionWebSocketDelegate, @unchecked Sendable {
    public enum State: Equatable, Sendable { case disconnected, connecting, waitingApproval, connected, denied, failed(String) }

    public let host: String
    public let port: Int
    let appName: String
    let tokenFile: URL?
    private var session: URLSession!
    private var task: URLSessionWebSocketTask?
    private let lock = NSLock()
    private var _state: State = .disconnected
    public var onState: (@Sendable (State) -> Void)?

    public var state: State { lock.lock(); defer { lock.unlock() }; return _state }

    public init(host: String, port: Int = 8002, appName: String = "Strapontin", tokenFile: URL?) {
        self.host = host; self.port = port; self.appName = appName; self.tokenFile = tokenFile
        super.init()
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 30
        session = URLSession(configuration: cfg, delegate: self, delegateQueue: nil)
    }

    private func set(_ s: State) {
        lock.lock(); let changed = _state != s; _state = s; lock.unlock()
        if changed { onState?(s) }
    }

    var token: String? {
        tokenFile.flatMap { try? String(contentsOf: $0, encoding: .utf8) }?.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    func saveToken(_ t: String) {
        guard let f = tokenFile else { return }
        try? FileManager.default.createDirectory(at: f.deletingLastPathComponent(), withIntermediateDirectories: true)
        FileManager.default.createFile(atPath: f.path, contents: Data(t.utf8), attributes: [.posixPermissions: 0o600])
    }

    var url: URL {
        var c = URLComponents()
        c.scheme = port == 8002 ? "wss" : "ws"
        c.host = host
        c.port = port
        c.path = "/api/v2/channels/samsung.remote.control"
        var q = [URLQueryItem(name: "name", value: Data(appName.utf8).base64EncodedString())]
        if port == 8002, let t = token, !t.isEmpty { q.append(URLQueryItem(name: "token", value: t)) }
        c.queryItems = q
        return c.url!
    }

    /// Se connecte ; attend la réponse de la télé (l'utilisateur doit peut-être cliquer « Autoriser »).
    public func connect() {
        guard task == nil else { return }
        set(.connecting)
        let t = session.webSocketTask(with: url)
        task = t
        t.resume()
        receive(t)
        // pas de réponse après 3 s : la télé affiche sa demande d'autorisation
        DispatchQueue.global().asyncAfter(deadline: .now() + 3) { [weak self] in
            if self?.state == .connecting { self?.set(.waitingApproval) }
        }
    }

    public func disconnect() {
        task?.cancel(with: .normalClosure, reason: nil)
        task = nil
        set(.disconnected)
    }

    private func receive(_ t: URLSessionWebSocketTask) {
        t.receive { [weak self] r in
            guard let self, self.task === t else { return }
            switch r {
            case .success(let m):
                var text = ""
                if case .string(let s) = m { text = s } else if case .data(let d) = m { text = String(decoding: d, as: UTF8.self) }
                self.handle(text)
                self.receive(t)
            case .failure(let e):
                self.task = nil
                if self.state != .denied { self.set(.failed(NetworkReason.describe(e))) }
            }
        }
    }

    func handle(_ text: String) {
        guard let j = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [String: Any],
              let event = j["event"] as? String else { return }
        switch event {
        case "ms.channel.connect":
            if let t = (j["data"] as? [String: Any])?["token"] as? String { saveToken(t) }
            set(.connected)
        case "ms.channel.unauthorized":
            set(.denied)
        case "ms.channel.timeOut":
            set(.failed("pas de réponse à la demande d'autorisation"))
        default: break
        }
    }

    /// Le message d'un appui sur une touche.
    static func message(_ key: RemoteKey) -> String {
        "{\"method\":\"ms.remote.control\",\"params\":{\"Cmd\":\"Click\",\"DataOfCmd\":\"\(key.rawValue)\",\"Option\":\"false\",\"TypeOfRemote\":\"SendRemoteKey\"}}"
    }

    public func press(_ key: RemoteKey) async throws {
        if task == nil { connect() }
        guard let task else { throw CastError.notSupported("recevoir les touches") }
        try await task.send(.string(Self.message(key)))
    }

    // le certificat de la télé est signé par elle-même : accepté pour cette télé seulement
    public func urlSession(_ s: URLSession, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        if challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
           challenge.protectionSpace.host == host, let trust = challenge.protectionSpace.serverTrust {
            completionHandler(.useCredential, URLCredential(trust: trust))
        } else {
            completionHandler(.performDefaultHandling, nil)
        }
    }

    /// Infos de la télé (http://télé:8001/api/v2/) : adresse MAC (allumage) et état d'alimentation.
    public static func info(host: String, session: URLSession = .shared) async -> (mac: String?, powerOn: Bool?, model: String?)? {
        guard let u = URL(string: "http://\(host):8001/api/v2/") else { return nil }
        var req = URLRequest(url: u, timeoutInterval: 3)
        req.httpMethod = "GET"
        guard let (d, _) = try? await session.data(for: req),
              let j = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any],
              let dev = j["device"] as? [String: Any] else { return nil }
        let power = (dev["PowerState"] as? String).map { $0.lowercased() == "on" }
        return (dev["wifiMac"] as? String, power, dev["modelName"] as? String)
    }
}

/// Allumage à distance (Wake-on-LAN) : le « paquet magique » envoyé à tout le réseau local.
public enum WakeOnLAN {
    public static func packet(mac: String) -> Data? {
        let bytes = mac.split(whereSeparator: { $0 == ":" || $0 == "-" }).compactMap { UInt8($0, radix: 16) }
        guard bytes.count == 6 else { return nil }
        var d = Data(repeating: 0xFF, count: 6)
        for _ in 0..<16 { d.append(contentsOf: bytes) }
        return d
    }

    @discardableResult
    public static func send(mac: String, broadcast: String = "255.255.255.255") -> Bool {
        guard let p = packet(mac: mac) else { return false }
        let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return false }
        defer { close(fd) }
        var on: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &on, socklen_t(MemoryLayout<Int32>.size))
        var ok = false
        for port: UInt16 in [9, 7] {
            var a = sockaddr_in()
            a.sin_family = sa_family_t(AF_INET); a.sin_port = port.bigEndian
            inet_pton(AF_INET, broadcast, &a.sin_addr)
            let n = p.withUnsafeBytes { b in
                withUnsafePointer(to: &a) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    sendto(fd, b.baseAddress, p.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
            }
            ok = ok || n == p.count
        }
        return ok
    }
}
