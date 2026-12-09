import Foundation

/// Les pistes réelles d'un fichier vidéo (son, sous-titres), lues dans son en-tête : pas de supposition d'après le nom.
public struct MediaTracks: Codable, Equatable, Sendable {
    public struct Track: Codable, Equatable, Sendable {
        /// Code de langue tel que le fichier le donne (« fre », « eng », « fr-FR »…), nil si non précisé.
        public var language: String?
        public var name: String?
        public var forced: Bool
        public init(language: String?, name: String? = nil, forced: Bool = false) {
            self.language = language; self.name = name; self.forced = forced
        }
    }
    public var audio: [Track]
    public var subtitles: [Track]
    /// Le fichier lu (nom seul), pour dire de quel épisode on parle dans une saison.
    public var file: String?

    public init(audio: [Track], subtitles: [Track], file: String? = nil) {
        self.audio = audio; self.subtitles = subtitles; self.file = file
    }

    /// « Son : anglais · Sous-titres : aucun ».
    public var summary: String {
        func list(_ t: [Track]) -> String {
            guard !t.isEmpty else { return "aucun" }
            var seen: [String] = []
            for x in t {
                var n = MediaTracks.languageName(x.language, title: x.name)
                if x.forced { n += " (forcés)" }
                if !seen.contains(n) { seen.append(n) }
            }
            return seen.joined(separator: ", ")
        }
        return "Son : \(list(audio)) · Sous-titres : \(list(subtitles))"
    }

    /// Le fichier a-t-il le son, ou des sous-titres complets, dans cette langue (« fr ») ?
    public func has(_ lang: String) -> (audio: Bool, subtitles: Bool) {
        (audio.contains { Self.same(lang, $0.language, $0.name) },
         subtitles.contains { !$0.forced && Self.same(lang, $0.language, $0.name) })
    }

    static let names: [String: String] = [
        "fr": "français", "fre": "français", "fra": "français", "en": "anglais", "eng": "anglais",
        "es": "espagnol", "spa": "espagnol", "de": "allemand", "ger": "allemand", "deu": "allemand",
        "it": "italien", "ita": "italien", "pt": "portugais", "por": "portugais", "nl": "néerlandais", "dut": "néerlandais",
        "nld": "néerlandais", "ja": "japonais", "jpn": "japonais", "ko": "coréen", "kor": "coréen", "zh": "chinois",
        "chi": "chinois", "zho": "chinois", "ar": "arabe", "ara": "arabe", "ru": "russe", "rus": "russe",
        "pl": "polonais", "pol": "polonais", "tr": "turc", "tur": "turc", "sv": "suédois", "swe": "suédois",
        "da": "danois", "dan": "danois", "no": "norvégien", "nor": "norvégien", "fi": "finnois", "fin": "finnois",
        "hi": "hindi", "hin": "hindi", "he": "hébreu", "heb": "hébreu", "el": "grec", "gre": "grec", "ell": "grec",
    ]

    /// La langue en clair. Sans code, le nom de la piste (« French », « VFF », « English SDH ») dit souvent la langue.
    public static func languageName(_ code: String?, title: String? = nil) -> String {
        if let c = code?.lowercased(), c != "und", !c.isEmpty {
            let base = String(c.split(separator: "-").first ?? Substring(c))
            if let n = names[base] { return n }
            return c
        }
        if let t = title?.lowercased() {
            if t.range(of: #"\bfr|vff|vfq|vfi|truefrench"#, options: .regularExpression) != nil { return "français" }
            if t.range(of: #"\beng|english"#, options: .regularExpression) != nil { return "anglais" }
        }
        return "langue non précisée"
    }

    static func same(_ lang: String, _ code: String?, _ title: String?) -> Bool {
        languageName(code, title: title) == languageName(lang)
    }
}

public enum MediaProbe {
    public enum Outcome: Equatable {
        case tracks(MediaTracks)
        /// L'en-tête n'est pas entier dans ce qui a été lu.
        case needMore
        /// Format non lu (ou fichier abîmé).
        case unsupported
    }

    public static let videoExtensions: Set<String> = ["mkv", "mp4", "m4v", "mov", "webm"]

    /// Lit les pistes au début d'un fichier (Matroska : les pistes sont toujours avant les images ; MP4 : si l'index est au début).
    public static func read(_ data: Data) -> Outcome {
        let b = [UInt8](data)
        if b.count >= 4, b[0] == 0x1A, b[1] == 0x45, b[2] == 0xDF, b[3] == 0xA3 { return Matroska.read(b) }
        if b.count >= 8, String(bytes: b[4..<8], encoding: .ascii) == "ftyp" { return MP4.read(b, fileSize: nil, file: nil) }
        if b.count < 8 || b.prefix(8).allSatisfy({ $0 == 0 }) { return .needMore }
        return .unsupported
    }

    /// Fichier entier sur le disque : MP4 dont l'index est à la fin compris.
    public static func read(fileAt url: URL) -> Outcome {
        guard let h = try? FileHandle(forReadingFrom: url) else { return .unsupported }
        defer { try? h.close() }
        let head = (try? h.read(upToCount: 8 << 20)) ?? Data()
        let r = read(head)
        if case .needMore = r, head.count >= 8, String(bytes: [UInt8](head)[4..<8], encoding: .ascii) == "ftyp" {
            let size = (try? h.seekToEnd()) ?? 0
            return MP4.read([UInt8](), fileSize: size, file: h)
        }
        return r
    }

    // MARK: Matroska (EBML)

    enum Matroska {
        static let segment: UInt32 = 0x18538067, tracks: UInt32 = 0x1654AE6B, trackEntry: UInt32 = 0xAE
        static let cluster: UInt32 = 0x1F43B675
        static let trackType: UInt32 = 0x83, language: UInt32 = 0x22B59C, languageBCP47: UInt32 = 0x22B59D
        static let name: UInt32 = 0x536E, forced: UInt32 = 0x55AA

        /// Identifiant EBML (marqueur de longueur gardé) ; nil si les octets manquent.
        static func id(_ b: [UInt8], _ p: inout Int) -> UInt32? {
            guard p < b.count, b[p] != 0 else { return nil }
            let len = b[p].leadingZeroBitCount + 1
            guard len <= 4, p + len <= b.count else { return nil }
            var v: UInt32 = 0
            for i in 0..<len { v = v << 8 | UInt32(b[p + i]) }
            p += len
            return v
        }

        /// Taille EBML ; -1 = inconnue (segment diffusé en direct).
        static func size(_ b: [UInt8], _ p: inout Int) -> Int64? {
            guard p < b.count, b[p] != 0 else { return nil }
            let len = b[p].leadingZeroBitCount + 1
            guard len <= 8, p + len <= b.count else { return nil }
            var v = UInt64(b[p] & (0xFF >> len))
            var allOnes = v == UInt64(0xFF >> len)
            for i in 1..<len { v = v << 8 | UInt64(b[p + i]); allOnes = allOnes && b[p + i] == 0xFF }
            p += len
            return allOnes ? -1 : Int64(v)
        }

        static func read(_ b: [UInt8]) -> Outcome {
            var p = 0
            // en-tête EBML puis segment
            while p < b.count {
                guard let i = id(b, &p), let s = size(b, &p) else { return .needMore }
                if i == segment { return readSegment(b, from: p, end: s < 0 ? Int.max : p + Int(s)) }
                guard s >= 0 else { return .unsupported }
                p += Int(s)
            }
            return .needMore
        }

        static func readSegment(_ b: [UInt8], from start: Int, end: Int) -> Outcome {
            var p = start
            while p < min(end, b.count) {
                guard let i = id(b, &p), let s = size(b, &p) else { return .needMore }
                if i == cluster { return .unsupported }   // des images avant les pistes : fichier anormal
                guard s >= 0 else { return .unsupported }
                if i == tracks {
                    guard p + Int(s) <= b.count else { return .needMore }
                    return .tracks(readTracks(b, p, p + Int(s)))
                }
                p += Int(s)
            }
            return p >= end ? .unsupported : .needMore
        }

        static func readTracks(_ b: [UInt8], _ start: Int, _ end: Int) -> MediaTracks {
            var audio: [MediaTracks.Track] = [], subs: [MediaTracks.Track] = []
            var p = start
            while p < end {
                guard let i = id(b, &p), let s = size(b, &p), s >= 0 else { break }
                let e = p + Int(s)
                if i == trackEntry {
                    var type = 0, lang: String? = nil, bcp: String? = nil, title: String? = nil, isForced = false
                    var q = p
                    while q < e {
                        guard let ci = id(b, &q), let cs = size(b, &q), cs >= 0, q + Int(cs) <= e else { break }
                        let v = Array(b[q..<q + Int(cs)])
                        switch ci {
                        case trackType: type = v.reduce(0) { $0 << 8 | Int($1) }
                        case language: lang = text(v)
                        case languageBCP47: bcp = text(v)
                        case name: title = text(v)
                        case forced: isForced = v.reduce(0) { $0 << 8 | Int($1) } != 0
                        default: break
                        }
                        q += Int(cs)
                    }
                    // sans élément Language, Matroska dit « eng » par défaut
                    let named = title?.lowercased().range(of: #"forc|forced"#, options: .regularExpression) != nil
                    let t = MediaTracks.Track(language: bcp ?? lang ?? "eng", name: title, forced: isForced || named)
                    if type == 2 { audio.append(t) } else if type == 17 { subs.append(t) }
                }
                p = e
            }
            return MediaTracks(audio: audio, subtitles: subs)
        }

        static func text(_ v: [UInt8]) -> String? {
            let s = String(decoding: v.prefix { $0 != 0 }, as: UTF8.self).trimmingCharacters(in: .whitespaces)
            return s.isEmpty ? nil : s
        }
    }

    // MARK: MP4 / MOV

    enum MP4 {
        /// `b` : le début du fichier ; ou bien `file` + `fileSize` pour aller chercher l'index (« moov ») où qu'il soit.
        static func read(_ b: [UInt8], fileSize: UInt64?, file: FileHandle?) -> Outcome {
            if let file, let fileSize {
                var off: UInt64 = 0
                while off + 8 <= fileSize {
                    try? file.seek(toOffset: off)
                    guard let h = try? file.read(upToCount: 16), h.count >= 8 else { return .unsupported }
                    let hb = [UInt8](h)
                    var size = UInt64(be32(hb, 0))
                    let type = String(bytes: hb[4..<8], encoding: .ascii) ?? ""
                    var header: UInt64 = 8
                    if size == 1, hb.count >= 16 { size = be64(hb, 8); header = 16 }
                    if size == 0 { size = fileSize - off }
                    guard size >= header else { return .unsupported }
                    if type == "moov" {
                        guard size < 64 << 20 else { return .unsupported }
                        try? file.seek(toOffset: off + header)
                        let body = [UInt8]((try? file.read(upToCount: Int(size - header))) ?? Data())
                        return .tracks(moov(body, 0, body.count))
                    }
                    off += size
                }
                return .unsupported
            }
            var p = 0
            while p + 8 <= b.count {
                var size = Int(be32(b, p)); let type = String(bytes: b[p + 4..<p + 8], encoding: .ascii) ?? ""
                var header = 8
                if size == 1 { guard p + 16 <= b.count else { return .needMore }; size = Int(be64(b, p + 8)); header = 16 }
                if size == 0 { return .needMore }
                guard size >= header else { return .unsupported }
                if type == "moov" {
                    guard p + size <= b.count else { return .needMore }
                    return .tracks(moov(b, p + header, p + size))
                }
                if type == "mdat" { return .needMore }   // index à la fin : il faudra le fichier entier
                p += size
            }
            return .needMore
        }

        static func be32(_ b: [UInt8], _ p: Int) -> UInt32 {
            UInt32(b[p]) << 24 | UInt32(b[p + 1]) << 16 | UInt32(b[p + 2]) << 8 | UInt32(b[p + 3])
        }
        static func be64(_ b: [UInt8], _ p: Int) -> UInt64 { UInt64(be32(b, p)) << 32 | UInt64(be32(b, p + 4)) }

        static func children(_ b: [UInt8], _ start: Int, _ end: Int) -> [(type: String, start: Int, end: Int)] {
            var out: [(String, Int, Int)] = [], p = start
            while p + 8 <= end {
                let size = Int(be32(b, p)); let type = String(bytes: b[p + 4..<p + 8], encoding: .ascii) ?? ""
                guard size >= 8, p + size <= end else { break }
                out.append((type, p + 8, p + size)); p += size
            }
            return out
        }

        static func moov(_ b: [UInt8], _ start: Int, _ end: Int) -> MediaTracks {
            var audio: [MediaTracks.Track] = [], subs: [MediaTracks.Track] = []
            for trak in children(b, start, end) where trak.type == "trak" {
                guard let mdia = children(b, trak.start, trak.end).first(where: { $0.type == "mdia" }) else { continue }
                let kids = children(b, mdia.start, mdia.end)
                var handler = "", lang: String? = nil
                if let h = kids.first(where: { $0.type == "hdlr" }), h.start + 12 <= h.end {
                    handler = String(bytes: b[h.start + 8..<h.start + 12], encoding: .ascii) ?? ""
                }
                if let m = kids.first(where: { $0.type == "mdhd" }) {
                    let version = b[m.start]
                    let lp = m.start + (version == 1 ? 32 : 20)
                    if lp + 2 <= m.end {
                        let v = UInt16(b[lp]) << 8 | UInt16(b[lp + 1])
                        let chars = [(v >> 10) & 31, (v >> 5) & 31, v & 31].map { Character(UnicodeScalar(UInt8($0) + 0x60)) }
                        let code = String(chars)
                        lang = code == "und" || v == 0 ? nil : code
                    }
                }
                let t = MediaTracks.Track(language: lang)
                if handler == "soun" { audio.append(t) } else if ["sbtl", "text", "subt", "clcp"].contains(handler) { subs.append(t) }
            }
            return MediaTracks(audio: audio, subtitles: subs)
        }
    }
}

/// Fichiers d'un torrent en cours, et les morceaux reçus (bit à 1, octet de poids fort d'abord).
public struct TorrentContent: Sendable {
    public struct File: Sendable {
        public var name: String
        public var length: Int64
        public var done: Int64
        public init(name: String, length: Int64, done: Int64) { self.name = name; self.length = length; self.done = done }
    }
    public var files: [File]
    public var pieces: Data
    public var pieceSize: Int64
    public var downloadDir: String
    public var sequential: Bool
    public var progress: Double

    public init(files: [File], pieces: Data, pieceSize: Int64, downloadDir: String, sequential: Bool, progress: Double) {
        self.files = files; self.pieces = pieces; self.pieceSize = pieceSize
        self.downloadDir = downloadDir; self.sequential = sequential; self.progress = progress
    }

    /// La première vidéo dans l'ordre des noms (premier épisode d'une saison), sans les extraits ni les bonus.
    public var firstVideo: Int? {
        let videos = files.indices.filter {
            let n = files[$0].name.lowercased()
            return MediaProbe.videoExtensions.contains((n as NSString).pathExtension) && !n.contains("sample")
        }
        return videos.min { files[$0].name.localizedStandardCompare(files[$1].name) == .orderedAscending }
    }

    /// Position du fichier dans le torrent (les fichiers sont mis bout à bout dans les morceaux).
    public func offset(of index: Int) -> Int64 { files.prefix(index).reduce(0) { $0 + $1.length } }

    /// Les `bytes` premiers octets du fichier sont-ils tous reçus ?
    public func hasStart(of index: Int, bytes: Int64) -> Bool {
        guard index < files.count, pieceSize > 0 else { return false }
        let f = files[index]
        if f.done >= f.length { return true }
        let start = offset(of: index), end = start + min(bytes, f.length)
        guard end > start else { return false }
        let b = [UInt8](pieces)
        for piece in Int(start / pieceSize)...Int((end - 1) / pieceSize) {
            let byte = piece / 8
            guard byte < b.count, b[byte] & (0x80 >> UInt8(piece % 8)) != 0 else { return false }
        }
        return true
    }
}
