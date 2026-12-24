import Foundation

/// Ce qu'est une entrée de playlist : une chaîne en direct, un film ou un épisode de série à la demande.
public enum IPTVKind: String, Codable, Sendable { case live, movie, series }

/// Une entrée de playlist M3U (#EXTINF + adresse).
public struct IPTVEntry: Codable, Hashable, Identifiable, Sendable {
    /// Stable d'une mise à jour de la playlist à l'autre : tvg-id s'il existe, sinon groupe + nom.
    public var id: String
    public var name: String
    public var url: String
    public var tvgId: String?
    public var logo: String?
    public var group: String
    public var number: Int?
    public var kind: IPTVKind
    /// Playlist d'origine.
    public var playlist: String
    /// Pays (voir `IPTVCountry`), absent des caches d'avant.
    public var country: String?

    public init(id: String, name: String, url: String, tvgId: String?, logo: String?, group: String, number: Int?,
                kind: IPTVKind, playlist: String, country: String? = nil) {
        self.id = id; self.name = name; self.url = url; self.tvgId = tvgId; self.logo = logo; self.group = group
        self.number = number; self.kind = kind; self.playlist = playlist; self.country = country
    }
}

/// Lecture rapide d'une playlist M3U / M3U8 étendue (dizaines de milliers d'entrées : une seule passe, pas de regex).
public enum M3UParser {
    public struct Result: Sendable {
        public var entries: [IPTVEntry]
        /// Guide XMLTV annoncé dans l'en-tête (url-tvg / x-tvg-url).
        public var guideURL: String?
    }

    public static func parse(_ text: String, playlist: String = "") -> Result {
        var entries: [IPTVEntry] = []
        entries.reserveCapacity(text.utf8.count / 120)
        var guide: String?
        var pending: (attrs: [String: String], title: String)?
        var groupOverride: String?
        var seen: [String: Int] = [:]
        var autoNumber = 0
        var explicit = Set<String>()

        text.enumerateLines { raw, _ in
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.isEmpty { return }
            if line.hasPrefix("#EXTM3U") {
                let a = attributes(line)
                guide = a["url-tvg"] ?? a["x-tvg-url"] ?? guide
            } else if line.hasPrefix("#EXTINF") {
                let (attrs, title) = extinf(line)
                pending = (attrs, title)
                groupOverride = nil
            } else if line.hasPrefix("#EXTGRP:") {
                groupOverride = String(line.dropFirst(8)).trimmingCharacters(in: .whitespaces)
            } else if line.hasPrefix("#") {
                return   // #EXTVLCOPT et autres : ignorés
            } else if let p = pending {
                let a = p.attrs
                let name = (p.title.isEmpty ? a["tvg-name"] : p.title) ?? line
                let group = a["group-title"] ?? groupOverride ?? "Autres"
                let kind = classify(url: line, group: group, attrs: a)
                if kind == .live { autoNumber += 1 }
                let number = a["tvg-chno"].flatMap { Int($0) } ?? a["channel-number"].flatMap { Int($0) }
                    ?? (kind == .live ? autoNumber : nil)
                var id = (a["tvg-id"].flatMap { $0.isEmpty ? nil : $0 } ?? "\(group)|\(name)").lowercased()
                // même tvg-id pour plusieurs entrées (qualités, sources de secours) : identifiants distincts
                if let n = seen[id] { seen[id] = n + 1; id += "#\(n + 1)" } else { seen[id] = 1 }
                if a["tvg-chno"] != nil || a["channel-number"] != nil { explicit.insert(playlist + "/" + id) }
                entries.append(IPTVEntry(id: playlist + "/" + id, name: name, url: line, tvgId: a["tvg-id"],
                                         logo: a["tvg-logo"].flatMap { $0.isEmpty ? nil : $0 }, group: group,
                                         number: number, kind: kind, playlist: playlist,
                                         country: IPTVCountry.detect(tvgCountry: a["tvg-country"], group: group, name: name,
                                                                     tvgId: a["tvg-id"])))
                pending = nil
            }
        }
        // numéros : ceux de la playlist s'il y en a ; sinon l'ordre des chaînes (1, 2, 3…)
        if entries.contains(where: { $0.kind == .live && $0.number != nil && explicit.contains($0.id) }) {
            for i in entries.indices where !explicit.contains(entries[i].id) { entries[i].number = nil }
        }
        return Result(entries: entries, guideURL: guide)
    }

    /// `#EXTINF:-1 tvg-id="x" group-title="Sport",Nom` → (attributs, nom). Les virgules dans les attributs entre
    /// guillemets ne coupent pas le nom.
    static func extinf(_ line: String) -> ([String: String], String) {
        let chars = Array(line)
        var inQuote = false
        var comma: Int?
        for (i, c) in chars.enumerated() {
            if c == "\"" { inQuote.toggle() } else if c == ",", !inQuote { comma = i; break }
        }
        guard let comma else { return (attributes(line), "") }
        let head = String(chars[..<comma])
        let title = String(chars[(comma + 1)...]).trimmingCharacters(in: .whitespaces)
        return (attributes(head), title)
    }

    /// `clé="valeur"` (ou `clé=valeur`), clés en minuscules.
    static func attributes(_ s: String) -> [String: String] {
        var out: [String: String] = [:]
        let chars = Array(s)
        var i = 0
        while i < chars.count {
            // nom de l'attribut : lettres, chiffres, tirets
            var j = i
            while j < chars.count, chars[j].isLetter || chars[j].isNumber || chars[j] == "-" || chars[j] == "_" { j += 1 }
            if j > i, j < chars.count, chars[j] == "=" {
                let key = String(chars[i..<j]).lowercased()
                var k = j + 1
                var value = ""
                if k < chars.count, chars[k] == "\"" {
                    k += 1
                    let start = k
                    while k < chars.count, chars[k] != "\"" { k += 1 }
                    value = String(chars[start..<min(k, chars.count)])
                    k += 1
                } else {
                    let start = k
                    while k < chars.count, chars[k] != " " { k += 1 }
                    value = String(chars[start..<k])
                }
                out[key] = value
                i = k
            } else {
                i = max(j, i + 1)
            }
        }
        return out
    }

    /// Direct, film ou série : l'adresse d'abord (Xtream : /movie/, /series/ ; fichiers .mp4, .mkv…), puis le groupe.
    static func classify(url: String, group: String, attrs: [String: String]) -> IPTVKind {
        let u = url.lowercased()
        if u.contains("/series/") { return .series }
        if u.contains("/movie/") { return .movie }
        let path = u.split(separator: "?").first.map(String.init) ?? u
        let vodExt = [".mp4", ".mkv", ".avi", ".mov", ".m4v", ".wmv"]
        let g = CatalogFold.fold(group)
        let seriesWords = ["serie", "series", "tv show", "shows", "saison"]
        if vodExt.contains(where: { path.hasSuffix($0) }) {
            return seriesWords.contains(where: { g.contains($0) }) || isEpisodeName(attrs["tvg-name"] ?? "") ? .series : .movie
        }
        // flux en direct évident : liste HLS, transport MPEG-TS, chemin /live/ — quel que soit le nom du groupe
        // (« FR | Cinéma », « UK | Séries » sont des bouquets de chaînes)
        if path.hasSuffix(".m3u8") || path.hasSuffix(".ts") || u.contains("/live/") { return .live }
        // adresse sans extension : seuls les groupes marqués VOD sont du catalogue
        if g.contains("vod") && !g.contains("live") {
            return seriesWords.contains(where: { g.contains($0) }) || isEpisodeName(attrs["tvg-name"] ?? "") ? .series : .movie
        }
        return .live
    }

    static func isEpisodeName(_ s: String) -> Bool {
        s.range(of: #"(?i)\bs\d{1,2}\s?e\d{1,3}\b"#, options: .regularExpression) != nil
    }
}

/// Mise à plat des textes pour la recherche : minuscules, sans accents, ponctuation en espaces.
public enum CatalogFold {
    public static func fold(_ s: String) -> String {
        let folded = s.folding(options: [.diacriticInsensitive, .caseInsensitive, .widthInsensitive], locale: Locale(identifier: "fr_FR"))
        var out = ""
        out.reserveCapacity(folded.count)
        var lastSpace = true
        for ch in folded.unicodeScalars {
            if CharacterSet.alphanumerics.contains(ch) { out.unicodeScalars.append(ch); lastSpace = false }
            else if !lastSpace { out.append(" "); lastSpace = true }
        }
        return lastSpace && !out.isEmpty ? String(out.dropLast()) : out
    }
}

/// Index de recherche des chaînes et du catalogue : préparé une fois (en tâche de fond), interrogé à chaque frappe.
/// Tolère accents, casse, préfixes, une petite faute par mot (≥ 4 lettres), le numéro de chaîne et le nom du groupe.
public struct IPTVSearchIndex: Sendable {
    struct Row: Sendable {
        var index: Int
        var name: String          // nom mis à plat
        var tokens: [[UInt8]]
        var group: String
        var number: Int?
    }
    private var rows: [Row] = []
    public private(set) var entries: [IPTVEntry] = []
    /// Noms de chaînes : comparés par leur clé normalisée (« canal + sport » = « CANAL+SPORT »).
    private var channelNames = false

    public init(_ entries: [IPTVEntry], channelNames: Bool = false) {
        self.entries = entries
        self.channelNames = channelNames
        rows = entries.enumerated().map { i, e in
            let n = channelNames ? ChannelName.key(e.name) : CatalogFold.fold(e.name)
            return Row(index: i, name: n, tokens: n.split(separator: " ").map { Array($0.utf8) },
                       group: CatalogFold.fold(e.group), number: e.number)
        }
    }

    /// Les meilleures correspondances, au plus `limit`.
    /// À pertinence égale, les favoris (`favorites`, identifiants) et le pays choisi passent devant, sans jamais doubler
    /// une correspondance plus exacte.
    public func search(_ query: String, kinds: Set<IPTVKind>? = nil, limit: Int = 200, favorites: Set<String> = [],
                       country: String? = nil) -> [IPTVEntry] {
        let q = channelNames ? ChannelName.searchKey(query) : CatalogFold.fold(query)
        guard !q.isEmpty else { return [] }
        let words = q.split(separator: " ").map { Array($0.utf8) }
        let number = Int(q)
        var scored: [(Int, Double)] = []
        for r in rows {
            if let kinds, !kinds.contains(entries[r.index].kind) { continue }
            var score = 0.0
            if let number, r.number == number { score += 100 }
            if r.name == q { score += 60 } else if r.name.hasPrefix(q) { score += 40 }
            var all = true
            for w in words {
                var best = 0.0
                for t in r.tokens {
                    if t == w { best = 10; break }
                    if t.count >= w.count, t.starts(with: w) { best = max(best, 7); continue }
                    // une faute : seulement si le mot commence pareil (première ou deuxième lettre), sinon trop coûteux
                    if best < 4, w.count >= 4, t.count >= 3, t[0] == w[0] || (t.count > 1 && t[1] == w[1]),
                       Self.closeEnough(t, w) { best = 4 }
                }
                if best == 0, r.group.contains(String(decoding: w, as: UTF8.self)) { best = 2 }
                if best == 0 { all = false; break }
                score += best
            }
            if !all {
                // la frappe tient dans le nom sans être un début de mot (« ance 5 »)
                if r.name.contains(q) { score += 25 } else if score < 25 { continue }
            }
            if score > 0 {
                let e = entries[r.index]
                let bonus = (favorites.contains(e.id) ? 3 : 0) + (country != nil && e.country == country ? 2 : 0)
                scored.append((r.index, score + Double(bonus) - Double(r.name.count) / 200))
            }   // à égalité, le nom le plus court
        }
        scored.sort { $0.1 != $1.1 ? $0.1 > $1.1 : $0.0 < $1.0 }
        return scored.prefix(limit).map { entries[$0.0] }
    }

    /// Une seule faute (lettre en trop, en moins, différente, ou deux lettres inversées) entre le mot tapé et le
    /// début d'un mot du nom.
    static func closeEnough(_ token: [UInt8], _ word: [UInt8]) -> Bool {
        for len in [word.count, word.count + 1, word.count - 1] where len > 0 && len <= token.count {
            if osa(token[0..<len], word[...]) <= 1 { return true }
        }
        return false
    }

    /// Distance d'édition avec inversion de deux lettres voisines (Damerau restreinte), sur des mots courts.
    static func osa(_ a: ArraySlice<UInt8>, _ b: ArraySlice<UInt8>) -> Int {
        let a = Array(a), b = Array(b)
        if a.isEmpty { return b.count }
        if b.isEmpty { return a.count }
        if abs(a.count - b.count) > 1 { return 2 }
        let w = b.count + 1
        var prev2 = [Int](repeating: 0, count: w), prev = Array(0...b.count), cur = [Int](repeating: 0, count: w)
        for i in 1...a.count {
            cur[0] = i
            var rowMin = cur[0]
            for j in 1...b.count {
                let cost = a[i - 1] == b[j - 1] ? 0 : 1
                var v = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + cost)
                if i > 1, j > 1, a[i - 1] == b[j - 2], a[i - 2] == b[j - 1] { v = min(v, prev2[j - 2] + 1) }
                cur[j] = v
                rowMin = min(rowMin, v)
            }
            if rowMin > 1 { return 2 }   // au-delà d'une faute : inutile de continuer
            prev2 = prev; prev = cur
        }
        return prev[b.count]
    }
}

/// Guide des programmes (XMLTV) : ce qui passe maintenant et ensuite, par chaîne.
public struct ProgramGuide: Sendable {
    public struct Program: Hashable, Sendable {
        public var start: Date
        public var stop: Date
        public var title: String
        public var detail: String?
        public init(start: Date, stop: Date, title: String, detail: String? = nil) {
            self.start = start; self.stop = stop; self.title = title; self.detail = detail
        }
    }
    public private(set) var programs: [String: [Program]] = [:]
    /// Nom de chaîne normalisé (« tf1 ») → identifiant du guide : quand les tvg-id de la playlist ne correspondent pas.
    public private(set) var names: [String: String] = [:]

    public init(programs: [String: [Program]] = [:], names: [String: String] = [:]) { self.programs = programs; self.names = names }

    /// Ce guide, complété par un autre pour les chaînes qu'il n'a pas (le premier garde la priorité).
    public func merged(with other: ProgramGuide) -> ProgramGuide {
        var p = programs, n = names
        for (k, v) in other.programs where p[k] == nil { p[k] = v }
        for (k, v) in other.names where n[k] == nil { n[k] = v }
        return ProgramGuide(programs: p, names: n)
    }

    /// « FR| TF1 HD », « TF1 FHD ᴴᴰ », « [FR] TF1 (1080p) » → « tf1 » ; « Canal+ » → « canalplus ».
    public static func normalizedName(_ raw: String) -> String {
        var s = raw.folding(options: [.diacriticInsensitive, .caseInsensitive, .widthInsensitive], locale: Locale(identifier: "fr_FR"))
        s = s.replacingOccurrences(of: #"\[[^\]]*\]|\([^)]*\)"#, with: " ", options: .regularExpression)
        // préfixes de pays des fournisseurs : « FR| », « FR: », « |FR| », « FR - »
        s = s.replacingOccurrences(of: #"^\W*[a-z]{2,3}\s*[|:\-]+\s*"#, with: "", options: .regularExpression)
        s = s.replacingOccurrences(of: "ᴴᴰ", with: " ").replacingOccurrences(of: "+", with: " plus ")
        let noise: Set<String> = ["hd", "fhd", "uhd", "sd", "4k", "8k", "hevc", "h265", "h264", "1080p", "720p", "1080", "720", "fr", "backup", "vip", "raw", "low", "multi", "tv"]
        let words = s.split { !$0.isLetter && !$0.isNumber }.map(String.init).filter { !noise.contains($0) }
        let out = words.joined()
        // « France 2 » garde son « france » (sinon « 2 ») ; « TV5 Monde » garde « tv5 »
        if out.count <= 1 || out.allSatisfy(\.isNumber) {
            return raw.folding(options: [.diacriticInsensitive, .caseInsensitive], locale: nil).filter { $0.isLetter || $0.isNumber }
        }
        return out
    }

    /// Programmes d'une chaîne : par son tvg-id, sinon par son nom.
    public func nowNext(id: String?, name: String, at date: Date = Date()) -> (now: Program?, next: Program?) {
        let byId = nowNext(id, at: date)
        if byId.now != nil || byId.next != nil { return byId }
        guard let ch = names[Self.normalizedName(name)] else { return (nil, nil) }
        return nowNext(ch, at: date)
    }

    public static func parse(_ data: Data, keepFrom from: Date = Date().addingTimeInterval(-6 * 3600),
                             until: Date = Date().addingTimeInterval(36 * 3600)) -> ProgramGuide {
        let d = XMLTVDelegate(from: from, until: until)
        let p = XMLParser(data: data)
        p.delegate = d
        p.parse()
        var out = d.programs
        for k in out.keys { out[k]?.sort { $0.start < $1.start } }
        var names: [String: String] = [:]
        for (id, list) in d.names where out[id] != nil {
            for n in list { let k = normalizedName(n); if !k.isEmpty, names[k] == nil { names[k] = id } }
        }
        return ProgramGuide(programs: out, names: names)
    }

    public var isEmpty: Bool { programs.isEmpty }
    /// Au moins une de ces chaînes (tvg-id) a des programmes.
    public func covers(_ ids: Set<String>) -> Bool { ids.contains { programs[$0.lowercased()] != nil } }
    /// Part des chaînes (tvg-id ou nom) qui ont des programmes.
    public func coverage(_ channels: [(id: String?, name: String)]) -> Double {
        guard !channels.isEmpty else { return 0 }
        let now = Date()
        let hit = channels.filter { let r = nowNext(id: $0.id, name: $0.name, at: now); return r.now != nil || r.next != nil }.count
        return Double(hit) / Double(channels.count)
    }

    /// (maintenant, ensuite) pour une chaîne (tvg-id, insensible à la casse).
    public func nowNext(_ channel: String?, at date: Date = Date()) -> (now: Program?, next: Program?) {
        guard let channel, let list = programs[channel.lowercased()] else { return (nil, nil) }
        guard let i = list.firstIndex(where: { $0.start <= date && date < $0.stop }) else {
            return (nil, list.first { $0.start > date })
        }
        return (list[i], i + 1 < list.count ? list[i + 1] : nil)
    }

    /// « 20250101203000 +0100 »
    static func date(_ s: String) -> Date? {
        let parts = s.split(separator: " ")
        guard let first = parts.first, first.count >= 14 else { return nil }
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = parts.count > 1 ? "yyyyMMddHHmmss Z" : "yyyyMMddHHmmss"
        f.timeZone = parts.count > 1 ? nil : TimeZone(identifier: "UTC")
        return f.date(from: parts.count > 1 ? "\(first.prefix(14)) \(parts[1])" : String(first.prefix(14)))
    }
}

private final class XMLTVDelegate: NSObject, XMLParserDelegate {
    let from: Date, until: Date
    var programs: [String: [ProgramGuide.Program]] = [:]
    var names: [String: [String]] = [:]
    private var channel: String?, displayName = ""
    private var current: (channel: String, start: Date, stop: Date)?
    private var title = "", desc = "", field = ""

    init(from: Date, until: Date) { self.from = from; self.until = until }

    func parser(_ parser: XMLParser, didStartElement name: String, namespaceURI: String?, qualifiedName: String?,
                attributes a: [String: String] = [:]) {
        if name == "programme", let ch = a["channel"], let s = a["start"].flatMap(ProgramGuide.date),
           let e = a["stop"].flatMap(ProgramGuide.date), e > from, s < until {
            current = (ch.lowercased(), s, e); title = ""; desc = ""
        }
        if name == "channel", let id = a["id"] { channel = id.lowercased() }
        if name == "display-name" { displayName = "" }
        field = name
    }

    func parser(_ parser: XMLParser, foundCharacters string: String) {
        if channel != nil, field == "display-name" { displayName += string; return }
        guard current != nil else { return }
        if field == "title" { title += string } else if field == "desc" { desc += string }
    }

    func parser(_ parser: XMLParser, didEndElement name: String, namespaceURI: String?, qualifiedName: String?) {
        if name == "display-name", let c = channel {
            let n = displayName.trimmingCharacters(in: .whitespacesAndNewlines)
            if !n.isEmpty { names[c, default: []].append(n) }
        }
        if name == "channel" { channel = nil }
        if name == "programme", let c = current {
            let t = title.trimmingCharacters(in: .whitespacesAndNewlines)
            programs[c.channel, default: []].append(.init(start: c.start, stop: c.stop, title: t.isEmpty ? "Programme" : t,
                                                          detail: desc.isEmpty ? nil : desc.trimmingCharacters(in: .whitespacesAndNewlines)))
            current = nil
        }
        field = ""
    }
}
