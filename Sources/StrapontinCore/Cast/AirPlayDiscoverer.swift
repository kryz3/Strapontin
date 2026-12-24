import Foundation

/// Les téléviseurs Samsung (et autres) s'annoncent en AirPlay même en veille, avec leur fabricant, leur modèle et leur
/// adresse matérielle (« deviceid ») : de quoi les montrer dans la liste et les allumer (Wake-on-LAN). Rien n'est envoyé
/// à la télé : on lit seulement ses annonces Bonjour.
public struct AirPlayDiscoverer: CastDiscoverer {
    public init() {}

    public func scan(timeout: TimeInterval, found: @escaping @Sendable (CastDevice) -> Void) async {
        let list = await withCheckedContinuation { (k: CheckedContinuation<[Announce], Never>) in
            let t = Thread {
                let b = Browser()
                k.resume(returning: b.run(timeout: timeout))
            }
            t.start()
        }
        for a in list {
            guard let d = Self.device(from: a) else { continue }
            found(d)
        }
    }

    struct Announce { var name: String; var txt: [String: String]; var host: String? }

    /// Une annonce AirPlay → une télé (seulement les téléviseurs : pas les Mac ni les enceintes).
    static func device(from a: Announce) -> CastDevice? {
        let maker = a.txt["manufacturer"] ?? ""
        let model = a.txt["model"] ?? ""
        guard maker.lowercased().contains("samsung") || maker.lowercased().contains("lg") || maker.lowercased().contains("sony")
                || maker.lowercased().contains("philips") || maker.lowercased().contains("panasonic") || maker.lowercased().contains("hisense"),
              let mac = a.txt["deviceid"], mac.count == 17 else { return nil }
        // l'identifiant AirPlay ressemble à une adresse MAC mais n'en est pas une (constaté sur une Samsung Q80C :
        // « deviceid » ≠ adresse de la carte réseau) : il ne sert pas à l'allumage. La vraie adresse vient de l'API Samsung
        // (wifiMac) quand la télé est allumée, et est retenue pour la fois suivante.
        var d = CastDevice(id: "airplay:" + mac.lowercased(), name: a.name, manufacturer: maker, model: model.isEmpty ? nil : model,
                           host: a.host ?? "", mac: nil)
        d.standby = true
        if maker.lowercased().contains("samsung") {
            d.samsung = SamsungEndpoint()
            d.capabilities = .samsung(year: Self.year(airPlayModel: model))
            d.capabilities.remoteKeys = true
        }
        d.capabilities.wake = false
        return d
    }

    /// « QCQ80 » → 2023 (C), « UCU7000 » → 2023, « QBQ80 » → 2022 ; nil si inconnu.
    static func year(airPlayModel m: String) -> Int? {
        let letters: [Character: Int] = ["R": 2019, "T": 2020, "A": 2021, "B": 2022, "C": 2023, "D": 2024, "F": 2025, "G": 2026]
        let u = Array(m.uppercased())
        guard u.count >= 3 else { return nil }
        return letters[u[1]]
    }

    /// Bonjour (NetService) sur un fil à lui, avec sa boucle d'événements.
    final class Browser: NSObject, NetServiceBrowserDelegate, NetServiceDelegate {
        private var services: [NetService] = []
        private var out: [Announce] = []

        func run(timeout: TimeInterval) -> [Announce] {
            let b = NetServiceBrowser()
            b.delegate = self
            b.searchForServices(ofType: "_airplay._tcp.", inDomain: "local.")
            RunLoop.current.run(until: Date().addingTimeInterval(timeout))
            b.stop()
            for s in services { s.stop() }
            return out
        }

        func netServiceBrowser(_ b: NetServiceBrowser, didFind s: NetService, moreComing: Bool) {
            services.append(s)
            s.delegate = self
            s.resolve(withTimeout: 2)
        }

        func netServiceDidResolveAddress(_ s: NetService) {
            var txt: [String: String] = [:]
            if let d = s.txtRecordData() {
                for (k, v) in NetService.dictionary(fromTXTRecord: d) { txt[k] = String(decoding: v, as: UTF8.self) }
            }
            var host: String?
            for a in s.addresses ?? [] {
                a.withUnsafeBytes { p in
                    guard let sa = p.baseAddress?.assumingMemoryBound(to: sockaddr.self), sa.pointee.sa_family == UInt8(AF_INET) else { return }
                    var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                    var sin = p.baseAddress!.assumingMemoryBound(to: sockaddr_in.self).pointee.sin_addr
                    inet_ntop(AF_INET, &sin, &buf, socklen_t(buf.count))
                    host = String(cString: buf)
                }
                if host != nil { break }
            }
            out.removeAll { $0.name == s.name }
            out.append(Announce(name: s.name, txt: txt, host: host))
        }
    }
}
