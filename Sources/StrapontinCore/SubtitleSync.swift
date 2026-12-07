import Foundation

// MARK: - Empreinte OpenSubtitles

/// L'empreinte « moviehash » d'OpenSubtitles : taille du fichier + somme (sur 64 bits, débordement ignoré) des mots
/// de 64 bits petit-boutistes des 64 premiers et des 64 derniers Kio. Deux fichiers identiques ont la même empreinte :
/// un sous-titre envoyé avec cette empreinte a été calé sur exactement ce fichier.
public enum OpenSubtitlesHash {
    public static let chunk = 65_536

    /// Calcul à partir de la taille et des deux morceaux (début, fin) déjà lus.
    public static func hash(size: UInt64, head: Data, tail: Data) -> String {
        var h = size
        for part in [head, tail] {
            part.withUnsafeBytes { raw in
                let words = raw.count / 8
                for i in 0..<words {
                    h &+= UInt64(littleEndian: raw.loadUnaligned(fromByteOffset: i * 8, as: UInt64.self))
                }
            }
        }
        return String(format: "%016llx", h)
    }

    /// Fichier local ; nil s'il est trop petit ou illisible.
    public static func hash(fileAt url: URL) -> String? {
        guard let fh = try? FileHandle(forReadingFrom: url) else { return nil }
        defer { try? fh.close() }
        guard let size = try? fh.seekToEnd(), size >= UInt64(chunk) else { return nil }
        do {
            try fh.seek(toOffset: 0)
            guard let head = try fh.read(upToCount: chunk), head.count == chunk else { return nil }
            try fh.seek(toOffset: size - UInt64(chunk))
            guard let tail = try fh.read(upToCount: chunk), tail.count == chunk else { return nil }
            return hash(size: size, head: head, tail: tail)
        } catch { return nil }
    }

    /// Flux HTTP (film à la demande) : deux requêtes partielles. nil si le serveur ne les accepte pas.
    public static func hash(remote url: URL, headers: [String: String] = [:], session: URLSession = .shared) async -> String? {
        func range(_ r: String) async -> (Data, HTTPURLResponse)? {
            var req = URLRequest(url: url, timeoutInterval: 10)
            for (k, v) in headers { req.setValue(v, forHTTPHeaderField: k) }
            req.setValue("bytes=\(r)", forHTTPHeaderField: "Range")
            guard let (d, resp) = try? await session.data(for: req), let http = resp as? HTTPURLResponse,
                  http.statusCode == 206 else { return nil }
            return (d, http)
        }
        guard let (head, resp) = await range("0-\(chunk - 1)"), head.count == chunk,
              let total = (resp.value(forHTTPHeaderField: "Content-Range")?.split(separator: "/").last).flatMap({ UInt64($0) }),
              total >= UInt64(chunk),
              let (tail, _) = await range("\(total - UInt64(chunk))-\(total - 1)"), tail.count == chunk
        else { return nil }
        return hash(size: total, head: head, tail: tail)
    }
}

// MARK: - Ressemblance de releases

/// À quel point le nom de release d'un sous-titre ressemble à celui de la vidéo : même groupe, même source (BluRay,
/// WEB…), même montage (version longue…), même résolution. Sert à trier quand aucune empreinte ne correspond.
public enum ReleaseSimilarity {
    static let editions = ["extended", "unrated", "uncut", "directors", "theatrical", "remastered", "imax", "criterion"]
    static let services = ["amzn", "nf", "dsnp", "hmax", "atvp", "pcok", "hulu", "max", "cr", "pmtp", "sky", "mycanal"]

    static func tokens(_ s: String) -> [String] {
        var name = s
        if let r = name.range(of: #"\.(mkv|mp4|avi|m4v|ts|srt|sub|ass|ssa|vtt)$"#, options: [.regularExpression, .caseInsensitive]) {
            name.removeSubrange(r)
        }
        return name.lowercased().split { !$0.isLetter && !$0.isNumber }.map(String.init)
    }

    /// Le groupe : ce qui suit le dernier tiret (« …x264-SPARKS »).
    static func group(_ s: String) -> String? {
        var name = s
        if let r = name.range(of: #"\.[A-Za-z0-9]{2,4}$"#, options: .regularExpression) { name.removeSubrange(r) }
        guard let dash = name.lastIndex(of: "-") else { return nil }
        let g = name[name.index(after: dash)...].lowercased().filter { $0.isLetter || $0.isNumber }
        return g.count >= 2 && g.count <= 20 ? g : nil
    }

    static func source(_ t: Set<String>, _ raw: String) -> String? {
        let l = raw.lowercased()
        if t.contains("remux") { return "remux" }
        if t.contains("bluray") || t.contains("bdrip") || t.contains("brrip") || t.contains("bdremux") || l.contains("blu-ray") { return "bluray" }
        if t.contains("webrip") { return "webrip" }
        if t.contains("webdl") || l.contains("web-dl") || t.contains("web") { return "webdl" }
        if t.contains("hdtv") { return "hdtv" }
        if t.contains("dvdrip") || t.contains("dvd") { return "dvd" }
        return nil
    }

    static func resolution(_ t: Set<String>) -> String? {
        ["2160p", "1080p", "720p", "576p", "480p"].first { t.contains($0) }
    }

    /// Note de ressemblance (plus c'est haut, mieux c'est ; 0 si on ne sait rien).
    public static func score(subtitle: String, video: String) -> Double {
        let a = tokens(subtitle), b = tokens(video)
        guard !a.isEmpty, !b.isEmpty else { return 0 }
        let sa = Set(a), sb = Set(b)
        var s = 0.0
        if let ga = group(subtitle), let gb = group(video), ga == gb { s += 5 }
        if let x = source(sa, subtitle), let y = source(sb, video) { s += x == y ? 2 : (x.hasPrefix("web") && y.hasPrefix("web") ? 1 : -1) }
        if let x = resolution(sa), let y = resolution(sb), x == y { s += 0.5 }
        for e in editions where sa.contains(e) != sb.contains(e) { s -= 5 }   // autre montage : pire que tout
        for e in editions where sa.contains(e) && sb.contains(e) { s += 2 }
        for v in services where sa.contains(v) && sb.contains(v) { s += 1 }
        let inter = Double(sa.intersection(sb).count), union = Double(sa.union(sb).count)
        return s + 2 * inter / max(1, union)
    }

    /// La meilleure note contre plusieurs noms (fichier, dossier du torrent).
    public static func score(subtitle: String, videos: [String]) -> Double {
        videos.map { score(subtitle: subtitle, video: $0) }.max() ?? 0
    }
}

// MARK: - Fichiers SRT

public struct SubtitleCue: Equatable, Sendable {
    public var start: Double
    public var end: Double
    public var text: String
    public init(start: Double, end: Double, text: String) { self.start = start; self.end = end; self.text = text }
}

public enum SRT {
    /// Texte d'un fichier de sous-titres : UTF-8 (avec ou sans BOM), UTF-16 avec BOM, sinon Windows-1252.
    public static func decode(_ data: Data) -> String? {
        if data.starts(with: [0xFF, 0xFE]) || data.starts(with: [0xFE, 0xFF]) { return String(data: data, encoding: .utf16) }
        if let s = String(data: data, encoding: .utf8) { return s.hasPrefix("\u{FEFF}") ? String(s.dropFirst()) : s }
        return String(data: data, encoding: .windowsCP1252) ?? String(data: data, encoding: .isoLatin1)
    }

    static let timing = try! NSRegularExpression(
        pattern: #"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})"#)

    /// Les répliques ; vide si ce n'est pas du SRT.
    public static func parse(_ text: String) -> [SubtitleCue] {
        let lines = text.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
            .components(separatedBy: "\n")
        var cues: [SubtitleCue] = []
        var i = 0
        while i < lines.count {
            let line = lines[i]
            let ns = line as NSString
            if let m = timing.firstMatch(in: line, range: NSRange(location: 0, length: ns.length)) {
                func n(_ k: Int) -> Double { Double(ns.substring(with: m.range(at: k))) ?? 0 }
                func ms(_ k: Int) -> Double {
                    let s = ns.substring(with: m.range(at: k))
                    return (Double(s) ?? 0) / pow(10, Double(s.count))
                }
                let start = n(1) * 3600 + n(2) * 60 + n(3) + ms(4)
                let end = n(5) * 3600 + n(6) * 60 + n(7) + ms(8)
                var body: [String] = []
                i += 1
                while i < lines.count, !lines[i].trimmingCharacters(in: .whitespaces).isEmpty {
                    // un numéro suivi d'un horaire sans ligne vide entre deux : nouvelle réplique
                    if i + 1 < lines.count, Int(lines[i].trimmingCharacters(in: .whitespaces)) != nil,
                       timing.firstMatch(in: lines[i + 1], range: NSRange(location: 0, length: (lines[i + 1] as NSString).length)) != nil { break }
                    body.append(lines[i]); i += 1
                }
                if end > start { cues.append(SubtitleCue(start: start, end: end, text: body.joined(separator: "\n"))) }
            } else {
                i += 1
            }
        }
        return cues
    }

    static func stamp(_ t: Double) -> String {
        let ms = Int((max(0, t) * 1000).rounded())
        return String(format: "%02d:%02d:%02d,%03d", ms / 3_600_000, ms / 60_000 % 60, ms / 1000 % 60, ms % 1000)
    }

    public static func write(_ cues: [SubtitleCue]) -> String {
        cues.enumerated().map { i, c in "\(i + 1)\n\(stamp(c.start)) --> \(stamp(c.end))\n\(c.text)\n" }.joined(separator: "\n")
    }

    /// t → t × ratio + décalage ; les répliques passées avant 0 disparaissent.
    public static func retime(_ cues: [SubtitleCue], offset: Double, ratio: Double) -> [SubtitleCue] {
        cues.compactMap { c in
            let s = c.start * ratio + offset, e = c.end * ratio + offset
            return e <= 0 ? nil : SubtitleCue(start: max(0, s), end: e, text: c.text)
        }
    }
}

// MARK: - Resynchro sur les voix

/// Cale un sous-titre sur la bande son, à la manière de ffsubsync : la vidéo et le sous-titre deviennent deux suites
/// de tranches de 10 ms (« quelqu'un parle » / « une réplique est affichée »), et on cherche par FFT le décalage qui
/// les fait le mieux coïncider. On recommence pour les rapports d'images/s courants (25 contre 23,976, etc.) : le
/// meilleur score donne le décalage et l'étirement. Ne gère pas les sous-titres d'un autre montage (scènes en plus).
public enum SubtitleAligner {
    /// Tranches par seconde.
    public static let rate = 100.0

    /// Rapports d'étirement essayés : t_vidéo = t_sous-titre × rapport + décalage.
    public static let ratios: [(ratio: Double, label: String)] = [
        (1, "Normale"),
        (25 / (24000.0 / 1001), "25 → 23,976 i/s"), ((24000.0 / 1001) / 25, "23,976 → 25 i/s"),
        (25.0 / 24, "25 → 24 i/s"), (24.0 / 25, "24 → 25 i/s"),
        (24 / (24000.0 / 1001), "24 → 23,976 i/s"), ((24000.0 / 1001) / 24, "23,976 → 24 i/s"),
    ]

    /// Cadence normalisée : 23,976, 24, 25, 29,97 ou 30 (50 → 25, 59,94 → 29,97, 48 → 24 : vidéo désentrelacée
    /// ou doublée). nil si on ne reconnaît rien.
    public static func standardFps(_ f: Double) -> Double? {
        guard f > 1 else { return nil }
        let base = f > 40 ? f / 2 : f
        let known = [24000.0 / 1001, 24, 25, 30000.0 / 1001, 30]
        guard let best = known.min(by: { abs($0 - base) < abs($1 - base) }), abs(best - base) < 0.03 else { return nil }
        return best
    }

    /// L'étirement qui fait passer un sous-titre fait pour `subtitleFps` sur une vidéo à `videoFps` : 23,976 → 25 donne
    /// 0,959 (la même scène arrive 4 % plus tôt dans une vidéo accélérée à 25 i/s). nil si l'une des deux est inconnue.
    public static func ratio(subtitleFps: Double, videoFps: Double) -> Double? {
        guard let s = standardFps(subtitleFps), let v = standardFps(videoFps) else { return nil }
        if abs(s - v) < 1e-6 { return 1 }
        return ratios.map(\.ratio).first { abs($0 - s / v) < 1e-6 } ?? s / v
    }

    /// Les étirements à essayer pour ce sous-titre sur cette vidéo, le plus probable d'abord. Cadence du sous-titre
    /// connue : un seul. Inconnue : la plupart des sous-titres sont faits pour du 23,976 ou du 24 (BluRay, WEB),
    /// quelques-uns pour du 25 (télé européenne).
    public static func candidates(subtitleFps: Double?, videoFps: Double?) -> [Double] {
        guard let v = videoFps.flatMap(standardFps) else { return ratios.map(\.ratio) }
        if let s = subtitleFps, let r = ratio(subtitleFps: s, videoFps: v) { return [r] }
        var out: [Double] = []
        for s in [24000.0 / 1001, 24, 25] { if let r = ratio(subtitleFps: s, videoFps: v), !out.contains(r) { out.append(r) } }
        return out
    }

    /// Garde les vitesses compatibles avec la durée : la dernière réplique ne peut pas tomber après la fin de la vidéo
    /// (à 2 s près). Un sous-titre de 21:02 sur une vidéo de 20:43 doit donc être accéléré (23,976 → 25 : 20:10).
    /// Si aucune ne convient (vidéo coupée, sous-titre d'un autre montage), on les garde toutes.
    public static func plausible(_ ratios: [Double], cues: [SubtitleCue], videoDuration: Double) -> [Double] {
        // les crédits ajoutés à la fin (« Sync by… », adresse d'un site) ne sont pas du dialogue
        let credit = #"(?i)sync|subtitle|sous-titr|addic7ed|opensubtitles|www\.|https?://|\.(com|org|net)\b"#
        let dialogue = cues.filter { $0.text.range(of: credit, options: .regularExpression) == nil }
        guard videoDuration > 60, let last = (dialogue.isEmpty ? cues : dialogue).map(\.end).max() else { return ratios }
        let ok = ratios.filter { last * $0 <= videoDuration + 2 }
        return ok.isEmpty ? ratios : ok
    }

    /// Ce que dit la durée de la vidéo comparée à celle annoncée par TMDb (en minutes, arrondie et souvent
    /// approximative) : version accélérée de 23,976/24 à 25 i/s (environ 4 % plus courte), version d'origine, ou on ne
    /// sait pas. Seulement à partir de 40 min : sur un épisode de sitcom, 4 % font moins d'une minute, et TMDb se
    /// trompe souvent de plus (How I Met Your Mother saison 6 : 23 min annoncées pour 21:37 réelles). Tolérance : 1 min,
    /// ou 2,5 % ; quand la durée tombe dans les deux fourchettes, on ne conclut rien.
    public enum Pace: Equatable, Sendable { case accelerated, original }

    public static func pace(videoDuration: Double, runtimeMinutes: Int?) -> Pace? {
        guard let m = runtimeMinutes, m >= 40, videoDuration > 300 else { return nil }
        let expected = Double(m) * 60
        let tol = max(60, expected * 0.025)
        let speedup = (24000.0 / 1001) / 25
        let original = abs(videoDuration - expected) <= tol
        let accelerated = abs(videoDuration - expected * speedup) <= tol * speedup
        if original == accelerated { return nil }
        return accelerated ? .accelerated : .original
    }

    /// La vitesse à donner tout seul à un sous-titre qui vient d'être chargé (sans écoute des voix), ou nil pour n'y
    /// pas toucher. Dans l'ordre :
    /// 1. le sous-titre déborde de la vidéo à vitesse normale : preuve directe, l'étirement le plus probable ;
    /// 2. vidéo en 25 i/s, durée TMDb sûre : accélérée → 23,976 → 25 ; d'origine → rien ;
    /// 3. cadences connues des deux côtés et différentes : l'étirement qui va de l'une à l'autre ;
    /// 4. streaming en 25 i/s, cadence du sous-titre inconnue : 23,976 → 25 d'office (la plupart des sous-titres sont
    ///    faits pour du 23,976, les flux européens en 25 sont accélérés ; choix de pj, 2026-12-05).
    /// Les écarts de 0,1 % (23,976 contre 24) sont ignorés : les fournisseurs annoncent souvent « 24 » pour du 23,976
    /// (How I Met Your Mother FR saison 7 : « 24 i/s », même durée que la version anglaise à 23,976).
    public static func autoRatio(cues: [SubtitleCue], subtitleFps: Double?, videoFps: Double?, videoDuration: Double,
                                 runtimeMinutes: Int?, stream: Bool) -> Double? {
        let v = videoFps.flatMap(standardFps)
        func meaningful(_ r: Double) -> Bool { abs(r - 1) > 0.002 }
        var byFps = candidates(subtitleFps: subtitleFps, videoFps: videoFps)
        // cadence annoncée par OpenSubtitles, mais le sous-titre déborde quand même de la vidéo : l'annonce est fausse
        // (ça arrive), on reprend toutes les cadences courantes
        if subtitleFps != nil, plausible(byFps + [0], cues: cues, videoDuration: videoDuration) == [0] {
            byFps = candidates(subtitleFps: nil, videoFps: videoFps)
        }
        let kept = plausible(byFps, cues: cues, videoDuration: videoDuration)
        if byFps.contains(1), !kept.contains(1), let r = kept.first(where: meaningful) { return r }
        if v == 25 {
            switch pace(videoDuration: videoDuration, runtimeMinutes: runtimeMinutes) {
            case .original: return nil
            case .accelerated: if let r = kept.first(where: { $0 < 1 && meaningful($0) }) { return r }
            case nil: break
            }
        }
        if !kept.contains(1), let r = kept.first, meaningful(r) { return r }
        if stream, subtitleFps == nil, v == 25, let r = kept.first(where: { $0 < 1 && meaningful($0) }) { return r }
        return nil
    }

    /// Décalage maximal cherché : 5 % de la durée, entre 30 s et 2 min. Au-delà, ce n'est plus un décalage mais un
    /// autre montage, et un « calage » à 2 min 39 sur un épisode de 20 min est forcément faux.
    public static func maxOffset(videoDuration: Double) -> Double {
        min(120, max(30, videoDuration * 0.05))
    }

    public static func label(ratio: Double) -> String {
        ratios.first { abs($0.ratio - ratio) < 1e-6 }?.label ?? String(format: "× %.4f", ratio)
    }

    public struct Result: Equatable, Sendable {
        public var offset: Double
        public var ratio: Double
        /// Score du meilleur calage, rapporté au nombre de tranches avec réplique (entre −1 et 1).
        public var score: Double
        /// Le même score sans rien changer, pour savoir si ça valait le coup.
        public var unchangedScore: Double
    }

    /// Voix à partir de l'énergie du son (tranches de 10 ms), ramenée entre 0 et 1 : bruit de fond → 0, voix et sons
    /// forts → 1. Détection simple, pas un vrai détecteur de voix : la musique compte aussi. Les morceaux analysés
    /// (tout le film, ou des extraits) sont posés à leur place ; ailleurs 0, qui ne pèse ni pour ni contre.
    public static func speech(segments: [(start: Double, energies: [Float])]) -> [Float] {
        let all = segments.flatMap(\.energies)
        guard all.count > 100, let end = segments.map({ Int($0.start * rate) + $0.energies.count }).max() else { return [] }
        func db(_ x: Float) -> Float { 10 * log10(max(x, 1e-10)) }
        let sorted = all.map(db).sorted()
        let low = sorted[Int(Double(sorted.count - 1) * 0.3)], high = sorted[Int(Double(sorted.count - 1) * 0.9)]
        var out = [Float](repeating: 0, count: end)
        guard high - low > 1 else { return out }
        for seg in segments {
            let first = Int(seg.start * rate)
            for (i, e) in seg.energies.enumerated() { out[first + i] = min(1, max(0, (db(e) - low) / (high - low))) }
        }
        return out
    }

    /// La suite du sous-titre : +1 quand une réplique est affichée, −1 sinon.
    static func mask(_ cues: [SubtitleCue], ratio: Double) -> [Double] {
        guard let last = cues.map(\.end).max() else { return [] }
        var m = [Double](repeating: -1, count: Int(last * ratio * rate) + 1)
        for c in cues {
            let a = max(0, Int(c.start * ratio * rate)), b = min(m.count, Int(c.end * ratio * rate))
            if a < b { for i in a..<b { m[i] = 1 } }
        }
        return m
    }

    /// Meilleur calage dans ±maxOffset secondes ; nil si l'un des deux est vide.
    public static func align(speech: [Float], cues: [SubtitleCue], maxOffset: Double = 900,
                             ratios: [Double] = SubtitleAligner.ratios.map(\.ratio)) -> Result? {
        guard !speech.isEmpty, !cues.isEmpty else { return nil }
        let r = speech.map(Double.init)
        let maxSubLength = mask(cues, ratio: ratios.max() ?? 1).count
        var n = 1
        while n < r.count + maxSubLength { n <<= 1 }
        var refRe = r + [Double](repeating: 0, count: n - r.count), refIm = [Double](repeating: 0, count: n)
        FFT.transform(&refRe, &refIm, inverse: false)

        var best: Result?
        var unchanged = 0.0
        let maxShift = Int(maxOffset * rate)
        for ratio in ratios {
            let m = mask(cues, ratio: ratio)
            let positives = Double(m.filter { $0 > 0 }.count)
            guard positives > 0 else { continue }
            var re = m + [Double](repeating: 0, count: n - m.count), im = [Double](repeating: 0, count: n)
            FFT.transform(&re, &im, inverse: false)
            // R · conj(S) : corrélation c[d] = Σ r[t] · s[t − d]
            for k in 0..<n {
                let a = refRe[k], b = refIm[k], c = re[k], d = im[k]
                re[k] = a * c + b * d
                im[k] = b * c - a * d
            }
            FFT.transform(&re, &im, inverse: true)
            var bestShift = 0, bestValue = -Double.infinity
            for shift in -maxShift...maxShift {
                let v = re[(shift % n + n) % n]
                if v > bestValue { bestValue = v; bestShift = shift }
            }
            // collé à la limite : le vrai maximum est au-delà, donc hors de portée ; on ne le croit pas
            if abs(bestShift) >= maxShift { continue }
            let score = bestValue / positives
            if ratio == 1 { unchanged = re[0] / positives }
            // un étirement doit vraiment faire mieux que « rien » pour être retenu
            let candidate = Result(offset: Double(bestShift) / rate, ratio: ratio, score: score, unchangedScore: 0)
            if let b = best {
                let margin = (ratio == 1 || b.ratio != 1) ? 0 : 0.02
                if score > b.score + margin { best = candidate }
            } else {
                best = candidate
            }
        }
        best?.unchangedScore = unchanged
        return best
    }
}

/// FFT radix 2 en place (taille : une puissance de 2). L'inverse est normalisée.
enum FFT {
    static func transform(_ re: inout [Double], _ im: inout [Double], inverse: Bool) {
        let n = re.count
        guard n > 1 else { return }
        var j = 0
        for i in 1..<n {
            var bit = n >> 1
            while j & bit != 0 { j ^= bit; bit >>= 1 }
            j |= bit
            if i < j { re.swapAt(i, j); im.swapAt(i, j) }
        }
        var len = 2
        while len <= n {
            let angle = (inverse ? 2 : -2) * Double.pi / Double(len)
            let wr = cos(angle), wi = sin(angle)
            var i = 0
            while i < n {
                var cr = 1.0, ci = 0.0
                for k in 0..<(len / 2) {
                    let a = i + k, b = a + len / 2
                    let tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr
                    re[b] = re[a] - tr; im[b] = im[a] - ti
                    re[a] += tr; im[a] += ti
                    let ncr = cr * wr - ci * wi
                    ci = cr * wi + ci * wr; cr = ncr
                }
                i += len
            }
            len <<= 1
        }
        if inverse { let s = 1 / Double(n); for i in 0..<n { re[i] *= s; im[i] *= s } }
    }
}
