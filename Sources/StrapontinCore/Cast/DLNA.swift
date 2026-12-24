import Foundation

// MARK: - Découverte

/// Trouve des appareils. Chaque façon de chercher (DLNA/SSDP, API Samsung, plus tard Chromecast) en est un.
public protocol CastDiscoverer: Sendable {
    /// Cherche pendant `timeout` secondes ; appelle `found` à chaque appareil (éventuellement plusieurs fois).
    func scan(timeout: TimeInterval, found: @escaping @Sendable (CastDevice) -> Void) async
}

/// SSDP (UPnP) : un M-SEARCH en multidiffusion, puis la description de chaque lecteur (MediaRenderer).
public struct SSDPDiscoverer: CastDiscoverer {
    /// Adresse de multidiffusion SSDP ; changée seulement par les essais (fausse télé sur la boucle locale).
    public var target: (host: String, port: UInt16)
    public var session: URLSession
    public init(target: (host: String, port: UInt16) = ("239.255.255.250", 1900), session: URLSession = .shared) {
        self.target = target; self.session = session
    }

    public func scan(timeout: TimeInterval, found: @escaping @Sendable (CastDevice) -> Void) async {
        let locations = await Self.search(target: target, timeout: timeout)
        await withTaskGroup(of: Void.self) { g in
            for loc in locations {
                g.addTask {
                    if let d = try? await UPnPDescription.load(loc, session: session) { found(d) }
                }
            }
        }
    }

    /// Les adresses de description (LOCATION) des lecteurs qui répondent.
    static func search(target: (host: String, port: UInt16), timeout: TimeInterval) async -> [URL] {
        await withCheckedContinuation { k in
            DispatchQueue.global(qos: .userInitiated).async {
                k.resume(returning: searchBlocking(target: target, timeout: timeout))
            }
        }
    }

    static func searchBlocking(target: (host: String, port: UInt16), timeout: TimeInterval) -> [URL] {
        let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return [] }
        defer { close(fd) }
        var ttl: UInt8 = 2
        setsockopt(fd, IPPROTO_IP, IP_MULTICAST_TTL, &ttl, socklen_t(MemoryLayout<UInt8>.size))
        var tv = timeval(tv_sec: 0, tv_usec: 250_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = target.port.bigEndian
        inet_pton(AF_INET, target.host, &addr.sin_addr)
        var out: [URL] = []
        let types = ["urn:schemas-upnp-org:device:MediaRenderer:1", "urn:schemas-upnp-org:service:AVTransport:1"]
        func send() {
            for st in types {
                let msg = "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: \(st)\r\n\r\n"
                _ = msg.withCString { p in
                    withUnsafePointer(to: &addr) {
                        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sendto(fd, p, strlen(p), 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
                    }
                }
            }
        }
        send()
        let end = Date().addingTimeInterval(timeout)
        var resent = false
        var buf = [UInt8](repeating: 0, count: 8192)
        while Date() < end {
            if !resent, Date() > end.addingTimeInterval(-timeout / 2) { send(); resent = true }   // l'UDP se perd : deux fois
            let n = recv(fd, &buf, buf.count, 0)
            guard n > 0 else { continue }
            let text = String(decoding: buf[0..<n], as: UTF8.self)
            if let loc = parseLocation(text), !out.contains(loc) { out.append(loc) }
        }
        return out
    }

    /// L'en-tête LOCATION d'une réponse SSDP.
    static func parseLocation(_ response: String) -> URL? {
        for line in response.components(separatedBy: "\r\n") {
            guard let c = line.firstIndex(of: ":") else { continue }
            if line[..<c].trimmingCharacters(in: .whitespaces).lowercased() == "location" {
                return URL(string: line[line.index(after: c)...].trimmingCharacters(in: .whitespaces))
            }
        }
        return nil
    }
}

// MARK: - Description UPnP

/// La description d'un appareil UPnP (XML) : nom, fabricant, modèle, services et leurs adresses.
public enum UPnPDescription {
    public static func load(_ url: URL, session: URLSession = .shared) async throws -> CastDevice? {
        var req = URLRequest(url: url, timeoutInterval: 5)
        req.setValue("Strapontin/1 UPnP/1.0 DLNADOC/1.50", forHTTPHeaderField: "User-Agent")
        let (data, _) = try await session.data(for: req)
        guard var d = parse(data, location: url) else { return nil }
        // ce qu'il accepte vraiment (GetProtocolInfo), en plus de son profil connu
        if let cm = d.dlna?.connectionManager, let mimes = try? await DLNAControl.protocolInfo(cm, session: session) {
            d.capabilities = d.isSamsung ? d.capabilities.union(.generic(mimeTypes: mimes)) : .generic(mimeTypes: mimes)
            d.capabilities.mimeTypes = mimes
            if d.isSamsung { d.capabilities.acceptsHLS = d.capabilities.acceptsHLS || mimes.contains { $0.lowercased().contains("mpegurl") } }
        }
        return d
    }

    /// Lit la description ; nil si ce n'est pas un lecteur (pas d'AVTransport).
    public static func parse(_ data: Data, location: URL) -> CastDevice? {
        let p = XMLTree.parse(data)
        guard let root = p else { return nil }
        let base = root.child("URLBase")?.text.flatMap(URL.init(string:)) ?? location
        guard let dev = root.child("device") else { return nil }
        let all = [dev] + dev.descendants("device")
        var services: [(type: String, control: URL, events: URL?)] = []
        for d in all {
            for s in d.child("serviceList")?.children("service") ?? [] {
                guard let type = s.child("serviceType")?.text, let c = s.child("controlURL")?.text,
                      let control = URL(string: c, relativeTo: base)?.absoluteURL else { continue }
                let ev = s.child("eventSubURL")?.text.flatMap { URL(string: $0, relativeTo: base)?.absoluteURL }
                services.append((type, control, ev))
            }
        }
        func service(_ name: String) -> (control: URL, events: URL?)? {
            services.first { $0.type.contains(":service:\(name):") }.map { ($0.control, $0.events) }
        }
        guard let av = service("AVTransport") else { return nil }
        let name = dev.child("friendlyName")?.text ?? location.host ?? "Télé"
        let maker = dev.child("manufacturer")?.text
        let model = [dev.child("modelName")?.text, dev.child("modelNumber")?.text].compactMap { $0 }.joined(separator: " ")
        let udn = dev.child("UDN")?.text ?? "dlna:\(location.host ?? name)"
        var d = CastDevice(id: udn, name: name, manufacturer: maker, model: model.isEmpty ? nil : model, host: location.host ?? "",
                           dlna: DLNAEndpoints(description: location, avTransport: av.control,
                                               renderingControl: service("RenderingControl")?.control,
                                               connectionManager: service("ConnectionManager")?.control,
                                               avTransportEvents: av.events))
        if d.isSamsung {
            d.capabilities = .samsung(year: samsungYear(model: model))
            d.capabilities.remoteKeys = true
            d.capabilities.wake = true
            d.samsung = SamsungEndpoint()
        } else {
            d.capabilities = .generic(mimeTypes: [])
        }
        d.capabilities.hasVolume = d.dlna?.renderingControl != nil
        return d
    }

    /// Année d'un téléviseur Samsung d'après son modèle (« QE55Q80TATXXC » → 2020, « UE43TU7105 » → 2020).
    /// La lettre de série : 2019 R, 2020 T, 2021 A, 2022 B, 2023 C, 2024 D, 2025 F ; nil si inconnue.
    public static func samsungYear(model: String) -> Int? {
        let m = model.uppercased()
        let letters: [Character: Int] = ["R": 2019, "T": 2020, "A": 2021, "B": 2022, "C": 2023, "D": 2024, "F": 2025, "G": 2026]
        // QE55Q80T, QE65QN90A, UE43TU7105, UE50AU7105
        if let r = m.range(of: #"^[A-Z]{2}\d{2}(Q|QN|LS|S)?\d{2,3}([A-Z])"#, options: .regularExpression),
           let c = m[r].last, let y = letters[c] { return y }
        if let r = m.range(of: #"^[A-Z]{2}\d{2}([A-Z])U\d"#, options: .regularExpression) {
            let s = m[r]; let c = s[s.index(s.startIndex, offsetBy: 4)]
            if let y = letters[c] { return y }
        }
        if m.contains("SAMSUNG") || m.isEmpty { return nil }
        return nil
    }
}

// MARK: - Pilotage (SOAP)

/// État lu sur la télé.
public struct RendererStatus: Equatable, Sendable {
    public enum State: String, Sendable { case playing, paused, stopped, transitioning, noMedia, unknown }
    public var state: State
    public var position: Double?
    public var duration: Double?
    public var volume: Int?
    public var muted: Bool?
    /// L'adresse que la télé lit (pour vérifier que c'est bien la nôtre).
    public var currentURI: String?
    public init(state: State, position: Double? = nil, duration: Double? = nil, volume: Int? = nil, muted: Bool? = nil, currentURI: String? = nil) {
        self.state = state; self.position = position; self.duration = duration; self.volume = volume; self.muted = muted
        self.currentURI = currentURI
    }
}

/// Pilote d'un lecteur : ce que la session lui demande. DLNA en est un ; d'autres pourront s'ajouter.
public protocol CastRenderer: Sendable {
    /// `byteSeek` : la télé peut avancer d'elle-même dans le fichier (sinon c'est l'app qui relance à la position).
    func load(_ url: URL, mime: String, title: String, duration: Double?, captions: URL?, artwork: URL?, byteSeek: Bool) async throws
    func play() async throws
    func pause() async throws
    func stop() async throws
    func seek(to seconds: Double) async throws
    func status() async throws -> RendererStatus
    func setVolume(_ v: Int) async throws
    func setMute(_ m: Bool) async throws
}

/// Erreur renvoyée par la télé (SOAP UPnPError).
public struct UPnPFault: Error, Equatable, Sendable {
    public var code: Int
    public var description: String
    /// Ce que veut dire le code, en clair.
    public var meaning: String {
        switch code {
        case 701: return "la télé n'était pas prête (elle changeait de vidéo)"
        case 702: return "aucune vidéo chargée"
        case 704: return "format de lecture non pris en charge"
        case 705: return "la télé est occupée à charger (transport verrouillé)"
        case 710: return "avance impossible dans ce fichier"
        case 711: return "position demandée invalide"
        case 712: return "mode de lecture non pris en charge"
        case 714: return "type de fichier refusé"
        case 715: return "contenu occupé"
        case 716: return "la télé n'arrive pas à ouvrir l'adresse de la vidéo"
        case 718: return "session de lecture perdue"
        case 401, 402: return "commande non reconnue"
        case 501: return "la télé n'a pas pu exécuter la commande"
        default: return description.isEmpty ? "erreur \(code)" : description
        }
    }

    /// Comment réagir : réessayer plus tard, ou c'est la vidéo elle-même qu'elle ne lit pas.
    public enum Kind { case notNow, videoRefused, unreachableURL, seekRefused, other }
    public var kind: Kind {
        switch code {
        case 701, 705, 715, 718, 501: return .notNow   // 705 « Transport is locked » : la QLED pendant son chargement
        case 704, 714: return .videoRefused
        case 716: return .unreachableURL
        case 710, 711: return .seekRefused
        default: return .other
        }
    }
}

public struct DLNAControl: CastRenderer {
    public let endpoints: DLNAEndpoints
    public let samsung: Bool
    public let session: URLSession

    public init(_ endpoints: DLNAEndpoints, samsung: Bool = false, session: URLSession? = nil) {
        self.endpoints = endpoints
        self.samsung = samsung
        self.session = session ?? {
            let c = URLSessionConfiguration.ephemeral
            c.timeoutIntervalForRequest = 6
            return URLSession(configuration: c)
        }()
    }

    static let avt = "urn:schemas-upnp-org:service:AVTransport:1"
    static let rc = "urn:schemas-upnp-org:service:RenderingControl:1"

    public func load(_ url: URL, mime: String, title: String, duration: Double?, captions: URL?, artwork: URL?, byteSeek: Bool) async throws {
        let didl = DIDL.item(url: url, mime: mime, title: title, duration: duration, captions: captions, artwork: artwork,
                             byteSeek: byteSeek)
        _ = try await call(endpoints.avTransport, Self.avt, "SetAVTransportURI",
                           [("InstanceID", "0"), ("CurrentURI", url.absoluteString), ("CurrentURIMetaData", didl)])
    }

    public func play() async throws { _ = try await call(endpoints.avTransport, Self.avt, "Play", [("InstanceID", "0"), ("Speed", "1")]) }
    public func pause() async throws { _ = try await call(endpoints.avTransport, Self.avt, "Pause", [("InstanceID", "0")]) }
    public func stop() async throws { _ = try await call(endpoints.avTransport, Self.avt, "Stop", [("InstanceID", "0")]) }

    public func seek(to seconds: Double) async throws {
        _ = try await call(endpoints.avTransport, Self.avt, "Seek",
                           [("InstanceID", "0"), ("Unit", "REL_TIME"), ("Target", DIDL.clock(seconds))])
    }

    public func status() async throws -> RendererStatus {
        let t = try await call(endpoints.avTransport, Self.avt, "GetTransportInfo", [("InstanceID", "0")])
        let p = try? await call(endpoints.avTransport, Self.avt, "GetPositionInfo", [("InstanceID", "0")])
        let state: RendererStatus.State
        switch t["CurrentTransportState"] ?? "" {
        case "PLAYING": state = .playing
        case "PAUSED_PLAYBACK", "PAUSED_RECORDING": state = .paused
        case "STOPPED": state = .stopped
        case "TRANSITIONING": state = .transitioning
        case "NO_MEDIA_PRESENT": state = .noMedia
        default: state = .unknown
        }
        var s = RendererStatus(state: state, position: p?["RelTime"].flatMap(DIDL.seconds),
                               duration: p?["TrackDuration"].flatMap(DIDL.seconds), currentURI: p?["TrackURI"])
        if let rc = endpoints.renderingControl {
            if let v = try? await call(rc, Self.rc, "GetVolume", [("InstanceID", "0"), ("Channel", "Master")]) {
                s.volume = v["CurrentVolume"].flatMap(Int.init)
            }
            if let m = try? await call(rc, Self.rc, "GetMute", [("InstanceID", "0"), ("Channel", "Master")]) {
                s.muted = m["CurrentMute"].map { $0 == "1" || $0.lowercased() == "true" }
            }
        }
        return s
    }

    public func setVolume(_ v: Int) async throws {
        guard let rc = endpoints.renderingControl else { throw UPnPFault(code: 401, description: "pas de réglage du volume") }
        _ = try await call(rc, Self.rc, "SetVolume", [("InstanceID", "0"), ("Channel", "Master"), ("DesiredVolume", "\(max(0, min(100, v)))")])
    }

    public func setMute(_ m: Bool) async throws {
        guard let rc = endpoints.renderingControl else { throw UPnPFault(code: 401, description: "pas de réglage du son") }
        _ = try await call(rc, Self.rc, "SetMute", [("InstanceID", "0"), ("Channel", "Master"), ("DesiredMute", m ? "1" : "0")])
    }

    /// Ce que la télé accepte (ConnectionManager.GetProtocolInfo → « http-get:*:video/mp4:* , … »).
    public static func protocolInfo(_ cm: URL, session: URLSession) async throws -> Set<String> {
        let r = try await DLNAControl(DLNAEndpoints(description: cm, avTransport: cm), session: session)
            .call(cm, "urn:schemas-upnp-org:service:ConnectionManager:1", "GetProtocolInfo", [])
        let sink = r["Sink"] ?? ""
        return Set(sink.split(separator: ",").compactMap { entry -> String? in
            let p = entry.split(separator: ":", omittingEmptySubsequences: false)
            return p.count >= 3 ? String(p[2]).trimmingCharacters(in: .whitespaces) : nil
        }.filter { !$0.isEmpty && $0 != "*" })
    }

    /// Un appel SOAP ; renvoie les valeurs de la réponse, ou lève l'erreur UPnP de la télé.
    func call(_ url: URL, _ service: String, _ action: String, _ args: [(String, String)]) async throws -> [String: String] {
        let body = args.map { "<\($0.0)>\(DIDL.escape($0.1))</\($0.0)>" }.joined()
        let env = """
        <?xml version="1.0" encoding="utf-8"?>
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:\(action) xmlns:u="\(service)">\(body)</u:\(action)></s:Body></s:Envelope>
        """
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.setValue("text/xml; charset=\"utf-8\"", forHTTPHeaderField: "Content-Type")
        req.setValue("\"\(service)#\(action)\"", forHTTPHeaderField: "SOAPACTION")
        req.setValue("Strapontin/1 UPnP/1.0 DLNADOC/1.50", forHTTPHeaderField: "User-Agent")
        req.httpBody = Data(env.utf8)
        // les ordres qui changent l'état (avance, nouvelle vidéo, lecture) : une Samsung peut mettre plus de 6 s à répondre
        if !action.hasPrefix("Get") { req.timeoutInterval = 20 }
        let t0 = Date()
        if !action.hasPrefix("Get") { CastSession.log?("ordre \(action)\(args.first { $0.0 == "Target" }.map { " \($0.1)" } ?? "")…") }
        let data: Data, resp: URLResponse
        do { (data, resp) = try await session.data(for: req) } catch {
            if !action.hasPrefix("Get") { CastSession.log?("ordre \(action) : pas de réponse (\(NetworkReason.describe(error)))") }
            throw error
        }
        let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
        let tree = XMLTree.parse(data)
        let err = tree?.descendants("UPnPError").first
        let fault = code >= 400 || tree?.descendants("Fault").isEmpty == false
        if !action.hasPrefix("Get") || fault {
            let ms = Int(Date().timeIntervalSince(t0) * 1000)
            let detail = fault ? " (UPnP \(err?.child("errorCode")?.text ?? "?") \(err?.child("errorDescription")?.text ?? ""))" : ""
            CastSession.log?("ordre \(action) → HTTP \(code) en \(ms) ms\(detail)")
        }
        if fault {
            throw UPnPFault(code: err?.child("errorCode")?.text.flatMap(Int.init) ?? code,
                            description: err?.child("errorDescription")?.text ?? "")
        }
        var out: [String: String] = [:]
        if let resp = tree?.descendants(action + "Response").first {
            for c in resp.children { out[c.name] = c.text ?? "" }
        }
        return out
    }
}

// MARK: - DIDL-Lite

public enum DIDL {
    /// La fiche de la vidéo, au format attendu par les télés (dont Samsung : sec:CaptionInfo pour les sous-titres).
    public static func item(url: URL, mime: String, title: String, duration: Double?, captions: URL?, artwork: URL?, byteSeek: Bool) -> String {
        let features = byteSeek ? "DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000"
                                : "DLNA.ORG_OP=00;DLNA.ORG_CI=1;DLNA.ORG_FLAGS=01300000000000000000000000000000"
        let dur = duration.map { " duration=\"\(clock($0)).000\"" } ?? ""
        var s = "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\""
            + " xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns:dlna=\"urn:schemas-dlna-org:metadata-1-0/\""
            + " xmlns:sec=\"http://www.sec.co.kr/\">"
            + "<item id=\"1\" parentID=\"0\" restricted=\"1\"><dc:title>\(escape(title))</dc:title>"
            + "<upnp:class>object.item.videoItem.movie</upnp:class>"
        if let artwork { s += "<upnp:albumArtURI>\(escape(artwork.absoluteString))</upnp:albumArtURI>" }
        s += "<res protocolInfo=\"http-get:*:\(mime):\(features)\"\(dur)>\(escape(url.absoluteString))</res>"
        if let captions {
            let c = escape(captions.absoluteString)
            s += "<res protocolInfo=\"http-get:*:text/srt:*\">\(c)</res>"
            s += "<sec:CaptionInfoEx sec:type=\"srt\">\(c)</sec:CaptionInfoEx><sec:CaptionInfo sec:type=\"srt\">\(c)</sec:CaptionInfo>"
        }
        return s + "</item></DIDL-Lite>"
    }

    public static func escape(_ s: String) -> String {
        s.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;")
            .replacingOccurrences(of: ">", with: "&gt;").replacingOccurrences(of: "\"", with: "&quot;")
    }

    /// 3725 → « 1:02:05 ».
    public static func clock(_ s: Double) -> String {
        let t = Int(max(0, s).rounded(.down))
        return String(format: "%d:%02d:%02d", t / 3600, (t / 60) % 60, t % 60)
    }

    /// « 1:02:05 », « 01:02:05.500 » → secondes ; nil pour « NOT_IMPLEMENTED » ou vide.
    public static func seconds(_ s: String) -> Double? {
        let p = s.split(separator: ":").map { Double($0) }
        guard p.count == 3, let h = p[0], let m = p[1], let sec = p[2] else { return nil }
        return h * 3600 + m * 60 + sec
    }
}

// MARK: - Petit lecteur XML

/// Arbre XML minimal (descriptions UPnP, réponses SOAP) ; les espaces de noms sont ignorés.
public final class XMLTree: NSObject, XMLParserDelegate {
    public let name: String
    public private(set) var children: [XMLTree] = []
    private var buffer = ""
    public var text: String? { let t = buffer.trimmingCharacters(in: .whitespacesAndNewlines); return t.isEmpty ? nil : t }
    weak var parent: XMLTree?

    init(name: String) { self.name = name }

    public static func parse(_ data: Data) -> XMLTree? {
        let root = XMLTree(name: "#document")
        let b = Builder(root)
        let p = XMLParser(data: data)
        p.delegate = b
        guard p.parse() else { return nil }
        return root.children.first
    }

    public func child(_ n: String) -> XMLTree? { children.first { $0.name == n } }
    public func children(_ n: String) -> [XMLTree] { children.filter { $0.name == n } }
    public func descendants(_ n: String) -> [XMLTree] {
        children.flatMap { ($0.name == n ? [$0] : []) + $0.descendants(n) }
    }

    private final class Builder: NSObject, XMLParserDelegate {
        var current: XMLTree
        init(_ root: XMLTree) { current = root }
        func parser(_ p: XMLParser, didStartElement e: String, namespaceURI: String?, qualifiedName q: String?, attributes a: [String: String]) {
            let local = e.split(separator: ":").last.map(String.init) ?? e
            let n = XMLTree(name: local)
            n.parent = current
            current.children.append(n)
            current = n
        }
        func parser(_ p: XMLParser, foundCharacters s: String) { current.buffer += s }
        func parser(_ p: XMLParser, didEndElement e: String, namespaceURI: String?, qualifiedName q: String?) {
            current = current.parent ?? current
        }
    }
}
