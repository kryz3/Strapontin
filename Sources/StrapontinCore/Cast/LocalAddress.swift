import Foundation

/// L'adresse IP du Mac que la télé peut joindre : celle de l'interface du même sous-réseau qu'elle.
public enum LocalAddress {
    public static func toward(_ host: String) -> String? {
        if host == "127.0.0.1" || host == "localhost" { return "127.0.0.1" }
        var target = in_addr()
        guard inet_pton(AF_INET, host, &target) == 1 else { return any() }
        var ifs: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifs) == 0, let first = ifs else { return nil }
        defer { freeifaddrs(ifs) }
        var fallback: String?
        for p in sequence(first: first, next: { $0.pointee.ifa_next }) {
            let i = p.pointee
            guard let a = i.ifa_addr, a.pointee.sa_family == UInt8(AF_INET), let m = i.ifa_netmask,
                  (Int32(i.ifa_flags) & IFF_LOOPBACK) == 0, (Int32(i.ifa_flags) & IFF_UP) != 0 else { continue }
            let addr = a.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            let mask = m.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            var x = in_addr(s_addr: addr)
            inet_ntop(AF_INET, &x, &buf, socklen_t(buf.count))
            let s = String(cString: buf)
            if addr & mask == target.s_addr & mask { return s }
            if fallback == nil, !s.hasPrefix("169.254.") { fallback = s }
        }
        return fallback
    }

    static func any() -> String? { toward("10.255.255.255") }
}
