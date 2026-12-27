import Foundation
import Network
@testable import StrapontinCore

/// Une fausse télé Samsung (DLNA), sur la boucle locale seulement : elle répond au M-SEARCH, donne sa description,
/// obéit aux commandes AVTransport / RenderingControl, et vient vraiment chercher la vidéo comme une Samsung
/// (HEAD avec getcontentFeatures.dlna.org, puis GET Range: bytes=0-). Elle applique les règles des Samsung documentées
/// par Universal Media Server / Jellyfin : types MIME acceptés, pas d'avance sans DLNA.ORG_OP=01.
final class FakeSamsungTV: @unchecked Sendable {
    let model: String
    /// Types MIME acceptés (ce que renvoie GetProtocolInfo) ; un autre type → erreur UPnP 714.
    var accepted = ["video/x-matroska", "video/mp4", "video/mpeg", "video/mp2t", "video/vnd.dlna.mpeg-tts", "video/avi"]
    /// Ne vient pas chercher la vidéo (télé derrière un pare-feu…).
    var neverFetch = false
    /// Arrête de lire le flux tout en disant « lecture » (réseau saturé, télé bloquée).
    var stall = false
    /// Comme la CU7105 : après « lecture », reste « arrêtée » ce temps-là avant de lire (chargement).
    var loadingStopped: TimeInterval = 0
    /// Comme la CU7105 avec un gros fichier : « TRANSITIONING » à 0 s un moment avant de lire.
    var slowTransition: TimeInterval = 0
    /// Réponse lente à SetAVTransportURI : la télé garde l'ancienne vidéo pendant ce temps (vu sur les Samsung).
    var setURIDelay: TimeInterval = 0
    /// Comme une Samsung : une avance la met « arrêtée » ; il faut un nouvel ordre « lecture ».
    var stopsOnSeek = false
    /// Comme la CU7105 (20/12) : « pas maintenant » (701) sur Play pendant ce temps après un changement de vidéo.
    var busyAfterLoad: TimeInterval = 0
    private var busyUntil: Date?
    /// Comme la CU7105 : refuse l'avance dans ce fichier (erreur 710).
    var refusesSeek = false
    /// Mode « hostile » (comme une vraie Samsung, en pire) : réponses lentes, « pas maintenant » (701) au hasard,
    /// avance refusée en HTTP 500 sans détail, connexions coupées sans réponse, arrêts passagers au chargement.
    var hostile = false
    private var rng = SystemRandomNumberGenerator()
    /// Fautes de l'app vues par la télé : la vidéo retirée (404) pendant qu'elle la lisait.
    private(set) var violations: [String] = []
    /// Combien de fois la télé a vraiment refusé la vidéo (714) : seul cas où l'app peut dire « refuse la vidéo ».
    private(set) var realRefusals = 0
    private var loadUntil: Date?
    /// Durée annoncée (GetPositionInfo).
    var trackDuration: Double = 20

    // ce qu'on fait sur la télé elle-même, sans l'app
    func externalPause() { let p = position; lock.lock(); basePos = p; state = "PAUSED_PLAYBACK"; lock.unlock() }
    func externalStop() { lock.lock(); state = "STOPPED"; basePos = 0; lock.unlock() }
    func switchSource() { lock.lock(); currentURI = "http://192.168.1.50:9000/autre-app/video.mp4"; state = "PLAYING"; basePos = 0; playStart = Date(); lock.unlock() }
    func jump(to t: Double) { lock.lock(); basePos = t; playStart = Date(); lock.unlock() }
    /// Arrivée à la fin : la télé s'arrête d'elle-même, en ayant dit la dernière position.
    func reachEnd() { lock.lock(); basePos = trackDuration; state = "STOPPED"; lock.unlock() }
    private(set) var readers = 0

    private(set) var httpPort: UInt16 = 0
    private(set) var ssdpPort: UInt16 = 0
    private let queue = DispatchQueue(label: "fake.tv")
    private var listener: NWListener?
    private var udp: Int32 = -1
    private let lock = NSLock()

    // état
    private(set) var actions: [String] = []
    /// Les ordres reçus, horodatés depuis la création de la fausse télé (pour recouper avec le journal d'une séance).
    private(set) var actionLog: [String] = []
    private let born = Date()
    private(set) var currentURI: String?
    private(set) var currentMeta: String?
    private(set) var fetches: [(method: String, headers: [String: String], status: Int, bytes: Int)] = []
    private(set) var state = "NO_MEDIA_PRESENT"
    private var playStart: Date?
    private var basePos: Double = 0
    private(set) var volume = 20
    private(set) var muted = false

    init(model: String = "QE55Q80TATXXC") { self.model = model }

    func start() throws {
        let l = try NWListener(using: .tcp, on: .any)
        let ready = DispatchSemaphore(value: 0)
        l.stateUpdateHandler = { if case .ready = $0 { ready.signal() } }
        l.newConnectionHandler = { [weak self] c in self?.serve(c) }
        l.start(queue: queue)
        _ = ready.wait(timeout: .now() + 3)
        httpPort = l.port!.rawValue
        listener = l
        // SSDP : un port UDP sur 127.0.0.1
        udp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        var a = sockaddr_in()
        a.sin_family = sa_family_t(AF_INET); a.sin_port = 0
        inet_pton(AF_INET, "127.0.0.1", &a.sin_addr)
        _ = withUnsafePointer(to: &a) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(udp, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        _ = withUnsafeMutablePointer(to: &a) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(udp, $0, &len) } }
        ssdpPort = UInt16(bigEndian: a.sin_port)
        let fd = udp, port = httpPort
        Thread {
            var buf = [UInt8](repeating: 0, count: 4096)
            while true {
                var from = sockaddr_in(); var fl = socklen_t(MemoryLayout<sockaddr_in>.size)
                let n = withUnsafeMutablePointer(to: &from) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { recvfrom(fd, &buf, buf.count, 0, $0, &fl) } }
                if n <= 0 { return }
                let msg = String(decoding: buf[0..<n], as: UTF8.self)
                guard msg.hasPrefix("M-SEARCH"), msg.contains("MediaRenderer") || msg.contains("AVTransport") || msg.contains("ssdp:all") else { continue }
                let reply = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: http://127.0.0.1:\(port)/dmr\r\nSERVER: SHP, UPnP/1.0, Samsung UPnP SDK/1.0\r\nST: urn:schemas-upnp-org:device:MediaRenderer:1\r\nUSN: uuid:fake-samsung::urn:schemas-upnp-org:device:MediaRenderer:1\r\n\r\n"
                _ = reply.withCString { p in withUnsafePointer(to: &from) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sendto(fd, p, strlen(p), 0, $0, fl) } } }
            }
        }.start()
    }

    func stop() { listener?.cancel(); if udp >= 0 { close(udp); udp = -1 } }

    var position: Double {
        lock.lock(); defer { lock.unlock() }
        guard state == "PLAYING", let s = playStart else { return basePos }
        return basePos + Date().timeIntervalSince(s)
    }

    // MARK: HTTP

    private func serve(_ c: NWConnection) {
        c.start(queue: queue)
        read(c, Data())
    }

    private func read(_ c: NWConnection, _ buf: Data) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] d, _, done, _ in
            guard let self else { return }
            var b = buf; if let d { b.append(d) }
            guard let end = b.range(of: Data("\r\n\r\n".utf8)) else { if !done { self.read(c, b) } else { c.cancel() }; return }
            let head = String(decoding: b[..<end.lowerBound], as: UTF8.self)
            let len = head.components(separatedBy: "\r\n").first { $0.lowercased().hasPrefix("content-length:") }
                .flatMap { Int($0.split(separator: ":")[1].trimmingCharacters(in: .whitespaces)) } ?? 0
            let body = b[end.upperBound...]
            if body.count < len { self.read(c, b); return }
            self.handle(c, head: head, body: String(decoding: body.prefix(len), as: UTF8.self))
        }
    }

    private func reply(_ c: NWConnection, _ status: Int, _ body: String, type: String = "text/xml; charset=\"utf-8\"") {
        let d = Data(body.utf8)
        let h = "HTTP/1.1 \(status) \(status == 200 ? "OK" : "Internal Server Error")\r\nContent-Type: \(type)\r\nContent-Length: \(d.count)\r\nConnection: close\r\n\r\n"
        c.send(content: Data(h.utf8) + d, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
    }

    private func handle(_ c: NWConnection, head: String, body: String) {
        let first = head.components(separatedBy: "\r\n")[0].split(separator: " ")
        let path = String(first[1])
        if path == "/dmr" { reply(c, 200, description); return }
        if !hostile, setURIDelay > 0, head.contains("#SetAVTransportURI") {
            queue.asyncAfter(deadline: .now() + setURIDelay) { [weak self] in self?.handleNow(c, head: head, body: body) }
            return
        }
        guard hostile else { handleNow(c, head: head, body: body); return }
        let isGet = head.contains("#Get")
        let roll = Double.random(in: 0..<1, using: &rng)
        if roll < (isGet ? 0.03 : 0.05) { c.cancel(); return }                      // coupée sans réponse
        let delay = isGet ? Double.random(in: 0..<0.3, using: &rng) : Double.random(in: 0..<2.5, using: &rng)
        queue.asyncAfter(deadline: .now() + delay) { [weak self] in self?.handleNow(c, head: head, body: body, hostileRoll: roll) }
    }

    private func handleNow(_ c: NWConnection, head: String, body: String, hostileRoll: Double = 1) {
        let action = head.components(separatedBy: "\r\n").first { $0.lowercased().hasPrefix("soapaction:") }?
            .split(separator: "#").last.map { $0.replacingOccurrences(of: "\"", with: "") } ?? ""
        lock.lock(); actions.append(action); actionLog.append(String(format: "%.2f:", Date().timeIntervalSince1970.truncatingRemainder(dividingBy: 1000)) + action); lock.unlock()
        if hostile, ["Play", "Seek", "SetAVTransportURI", "Pause"].contains(action), hostileRoll > 0.85 {
            reply(c, 500, "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><s:Fault><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>701</errorCode><errorDescription>Transition not available</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>")
            return
        }
        if hostile, action == "Seek", hostileRoll > 0.7 {
            reply(c, 500, "")   // comme la CU7105 : 500 sans explication
            return
        }
        func arg(_ n: String) -> String? {
            guard let a = body.range(of: "<\(n)>"), let b = body.range(of: "</\(n)>", range: a.upperBound..<body.endIndex) else { return nil }
            return String(body[a.upperBound..<b.lowerBound])
                .replacingOccurrences(of: "&lt;", with: "<").replacingOccurrences(of: "&gt;", with: ">")
                .replacingOccurrences(of: "&quot;", with: "\"").replacingOccurrences(of: "&amp;", with: "&")
        }
        func ok(_ inner: String = "") {
            reply(c, 200, "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:\(action)Response xmlns:u=\"urn:schemas-upnp-org:service:x:1\">\(inner)</u:\(action)Response></s:Body></s:Envelope>")
        }
        func fault(_ code: Int, _ d: String) {
            reply(c, 500, "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>\(code)</errorCode><errorDescription>\(d)</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>")
        }
        switch action {
        case "GetProtocolInfo":
            ok("<Source></Source><Sink>\(accepted.map { "http-get:*:\($0):*" }.joined(separator: ","))</Sink>")
        case "SetAVTransportURI":
            let meta = arg("CurrentURIMetaData") ?? ""
            // le type annoncé dans la fiche DIDL doit être accepté
            guard let r = meta.range(of: "protocolInfo=\"http-get:*:"),
                  let mime = meta[r.upperBound...].split(separator: ":").first.map(String.init),
                  accepted.contains(mime) else { realRefusals += 1; fault(714, "Illegal MIME-type"); return }
            lock.lock(); currentURI = arg("CurrentURI"); currentMeta = meta; state = "STOPPED"; basePos = 0
            if busyAfterLoad > 0 { busyUntil = Date().addingTimeInterval(busyAfterLoad) }
            if hostile { loadUntil = nil; loadingStopped = 0; busyUntil = Bool.random(using: &rng) ? Date().addingTimeInterval(1.5) : nil }
            lock.unlock()
            ok()
        case "Play":
            guard let uri = currentURI else { fault(701, "Transition not available"); return }
            if let b = busyUntil, Date() < b { fault(701, "Transition not available"); return }
            if stopsOnSeek, state == "STOPPED", playStart != nil, loadUntil == nil, basePos > 0 {
                lock.lock(); state = "PLAYING"; playStart = Date(); lock.unlock(); ok(); return
            }
            lock.lock(); state = "TRANSITIONING"; lock.unlock()
            ok()
            if neverFetch { return }
            if slowTransition > 0 {
                let d = slowTransition
                Task { [weak self] in
                    try? await Task.sleep(nanoseconds: UInt64(d * 1e9))
                    guard let self else { return }
                    self.lock.lock(); let still = self.currentURI == uri; self.lock.unlock()
                    guard still else { return }
                    self.fetch(uri) { [weak self] fine in
                        guard let self else { return }
                        self.lock.lock(); self.state = fine ? "PLAYING" : "STOPPED"; self.playStart = Date(); self.lock.unlock()
                    }
                }
                return
            }
            if hostile, loadingStopped == 0, Bool.random(using: &rng) { loadingStopped = Double.random(in: 1..<4, using: &rng) }
            if loadingStopped > 0, loadUntil == nil {
                // chargement façon CU7105 : « STOPPED » un moment, puis lecture seulement sur un nouvel ordre
                lock.lock(); state = "STOPPED"; loadUntil = Date().addingTimeInterval(loadingStopped); lock.unlock()
                fetch(uri) { _ in }
                return
            }
            if let u = loadUntil, Date() < u { lock.lock(); state = "STOPPED"; lock.unlock(); return }   // encore en chargement
            if loadUntil != nil {
                lock.lock(); state = "PLAYING"; playStart = Date(); let reading = readers > 0; lock.unlock()
                // une télé qui lit tire la vidéo : si sa connexion de chargement est tombée, elle en rouvre une
                if !reading { fetch(uri) { _ in } }
                return
            }
            fetch(uri) { [weak self] fine in
                guard let self else { return }
                self.lock.lock()
                self.state = fine ? "PLAYING" : "STOPPED"
                self.playStart = Date()
                self.lock.unlock()
            }
        case "Pause":
            let p = position
            lock.lock(); basePos = p; state = "PAUSED_PLAYBACK"; lock.unlock()
            ok()
        case "Stop":
            lock.lock(); state = "STOPPED"; basePos = 0; lock.unlock()
            ok()
        case "Seek":
            // pas d'avance sur une ressource qui ne l'annonce pas (DLNA.ORG_OP=01)
            guard currentMeta?.contains("DLNA.ORG_OP=01") == true, !refusesSeek else { fault(710, "Seek mode not supported"); return }
            let t = arg("Target").flatMap(DIDL.seconds) ?? 0
            lock.lock(); basePos = t; playStart = Date(); if stopsOnSeek { state = "STOPPED" }; lock.unlock()
            ok()
        case "GetTransportInfo":
            ok("<CurrentTransportState>\(state)</CurrentTransportState><CurrentTransportStatus>OK</CurrentTransportStatus><CurrentSpeed>1</CurrentSpeed>")
        case "GetPositionInfo":
            ok("<Track>1</Track><TrackDuration>\(DIDL.clock(trackDuration))</TrackDuration><TrackURI>\(DIDL.escape(currentURI ?? ""))</TrackURI><RelTime>\(DIDL.clock(position))</RelTime><AbsTime>NOT_IMPLEMENTED</AbsTime>")
        case "GetVolume": ok("<CurrentVolume>\(volume)</CurrentVolume>")
        case "SetVolume": volume = Int(arg("DesiredVolume") ?? "") ?? volume; ok()
        case "GetMute": ok("<CurrentMute>\(muted ? 1 : 0)</CurrentMute>")
        case "SetMute": muted = arg("DesiredMute") == "1"; ok()
        default: fault(401, "Invalid Action")
        }
    }

    /// Comme une Samsung : HEAD (avec getcontentFeatures.dlna.org), puis GET depuis le début ; lit 256 Ko.
    private func fetch(_ uri: String, done: @escaping (Bool) -> Void) {
        guard let url = URL(string: uri) else { done(false); return }
        Task {
            var head = URLRequest(url: url); head.httpMethod = "HEAD"
            head.setValue("1", forHTTPHeaderField: "getcontentFeatures.dlna.org")
            head.setValue("SEC_HHP_[TV] Samsung Q80 Series (55)/1.0 DLNADOC/1.50", forHTTPHeaderField: "User-Agent")
            if let (_, r) = try? await URLSession.shared.data(for: head), let h = r as? HTTPURLResponse {
                record("HEAD", h, 0)
            }
            var get = URLRequest(url: url)
            get.setValue("bytes=0-", forHTTPHeaderField: "Range")
            get.setValue("1", forHTTPHeaderField: "getcontentFeatures.dlna.org")
            guard let (bytes, r) = try? await URLSession.shared.bytes(for: get), let h = r as? HTTPURLResponse else { done(false); return }
            if h.statusCode == 404 {
                lock.lock()
                let mine = currentURI == uri, st = state
                if mine, st == "PLAYING" || st == "TRANSITIONING" {
                    violations.append("404 pendant \(st) sur \(url.lastPathComponent) ; derniers ordres : \(actions.suffix(6).joined(separator: ","))")
                }
                lock.unlock()
            }
            var n = 0
            var reported = false
            lock.lock(); readers += 1; lock.unlock()
            defer { lock.lock(); readers -= 1; lock.unlock() }
            // lit comme une télé : en continu, tant que c'est notre vidéo qu'elle joue
            do {
                for try await _ in bytes {
                    n += 1
                    if n == 64 * 1024, !reported { record("GET", h, n); reported = true; done(h.statusCode < 400) }
                    if n % 65536 == 0 {
                        lock.lock(); let mine = currentURI == uri, stalled = stall, stopped = state == "STOPPED" && loadUntil == nil; lock.unlock()
                        if !mine || stopped { break }   // pendant le chargement, la télé garde sa connexion
                        while stall { try await Task.sleep(nanoseconds: 100_000_000); lock.lock(); let st = stall; lock.unlock(); if !st { break }; _ = stalled }
                        try await Task.sleep(nanoseconds: 2_000_000)
                    }
                }
            } catch {}
            if !reported { record("GET", h, n); done(h.statusCode < 400 && n > 0) }
        }
    }

    private func record(_ m: String, _ h: HTTPURLResponse, _ n: Int) {
        var hs: [String: String] = [:]
        for (k, v) in h.allHeaderFields { hs["\(k)".lowercased()] = "\(v)" }
        lock.lock(); fetches.append((m, hs, h.statusCode, n)); lock.unlock()
    }

    var description: String {
        """
        <?xml version="1.0"?>
        <root xmlns="urn:schemas-upnp-org:device-1-0" xmlns:sec="http://www.sec.co.kr/dlna">
         <specVersion><major>1</major><minor>0</minor></specVersion>
         <device>
          <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
          <friendlyName>[TV] Salon</friendlyName>
          <manufacturer>Samsung Electronics</manufacturer>
          <modelName>\(model)</modelName>
          <UDN>uuid:fake-samsung</UDN>
          <serviceList>
           <service><serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType><serviceId>urn:upnp-org:serviceId:RenderingControl</serviceId><controlURL>/upnp/control/RenderingControl1</controlURL><eventSubURL>/upnp/event/RenderingControl1</eventSubURL><SCPDURL>/rc.xml</SCPDURL></service>
           <service><serviceType>urn:schemas-upnp-org:service:ConnectionManager:1</serviceType><serviceId>urn:upnp-org:serviceId:ConnectionManager</serviceId><controlURL>/upnp/control/ConnectionManager1</controlURL><eventSubURL>/upnp/event/ConnectionManager1</eventSubURL><SCPDURL>/cm.xml</SCPDURL></service>
           <service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType><serviceId>urn:upnp-org:serviceId:AVTransport</serviceId><controlURL>/upnp/control/AVTransport1</controlURL><eventSubURL>/upnp/event/AVTransport1</eventSubURL><SCPDURL>/avt.xml</SCPDURL></service>
          </serviceList>
         </device>
        </root>
        """
    }
}
