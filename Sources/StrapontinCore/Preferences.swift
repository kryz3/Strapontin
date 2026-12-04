import Foundation

/// La langue voulue, en un mot : elle décide des versions téléchargées, de l'ordre des versions en streaming, et des
/// pistes audio et sous-titres du lecteur.
public enum LanguagePref: String, Codable, CaseIterable, Sendable, Identifiable {
    case vf = "VF", vostfr = "VOSTFR", vo = "VO"
    public var id: String { rawValue }

    public var label: String {
        switch self {
        case .vf: "Français (VF)"
        case .vostfr: "Version originale sous-titrée (VOSTFR)"
        case .vo: "Version originale sans sous-titres"
        }
    }

    /// Ordre de préférence des versions à télécharger.
    public var releaseOrder: [ReleaseLanguage] {
        switch self {
        case .vf: [.multi, .vff, .french, .vfq, .vostfr]
        case .vostfr: [.vostfr, .multi, .vff, .french, .vfq]
        case .vo: [.multi, .vostfr, .vff, .french, .vfq]
        }
    }

    /// Langues audio pour mpv (codes ISO), dans l'ordre.
    public var audioCodes: String {
        switch self {
        case .vf: "fre,fra,fr,eng,en"
        // l'original : tout sauf le français, le français en dernier recours
        case .vostfr, .vo: "eng,en,jpn,ja,kor,ko,spa,es,ita,it,ger,deu,de,por,pt,fre,fra,fr"
        }
    }

    /// Langues de sous-titres pour mpv.
    public var subtitleCodes: String {
        switch self {
        case .vf, .vostfr: "fre,fra,fr"
        case .vo: ""
        }
    }

    /// Sous-titres quand l'audio est déjà dans la langue voulue : en VF, seulement les sous-titres « forcés »
    /// (panneaux, dialogues étrangers).
    public var subsWithMatchingAudio: String { self == .vf ? "forced" : "yes" }

    /// D'après l'ancien réglage (langue de recherche des téléchargements).
    public static func migrated(from order: [ReleaseLanguage]) -> LanguagePref {
        order.first == .vostfr ? .vostfr : .vf
    }
}

/// Les préférences générales : une langue, une qualité, des tailles maximales.
public struct MyPreferences: Codable, Equatable, Sendable {
    public var language: LanguagePref = .vf
    public var quality: QualityChoice = .fullHD
    /// En Go ; 0 = sans limite.
    public var maxMovieGB: Double = 4
    public var maxEpisodeGB: Double = 2
    public init() {}
}

/// Ce qu'on a choisi pour un film ou une série précise ; passe avant les préférences générales. Pour une série,
/// vaut pour tous ses épisodes (lecture, épisode suivant, téléchargement automatique).
public struct TitleChoice: Codable, Equatable, Sendable {
    public enum Source: String, Codable, Sendable { case file, stream }
    public var language: LanguagePref?
    public var quality: QualityChoice?
    /// Fichier téléchargé (par défaut quand il existe) ou streaming.
    public var source: Source?
    /// La version en streaming choisie, par son libellé (« Full HD · VOSTFR »).
    public var streamVersion: String?
    public init(language: LanguagePref? = nil, quality: QualityChoice? = nil, source: Source? = nil, streamVersion: String? = nil) {
        self.language = language; self.quality = quality; self.source = source; self.streamVersion = streamVersion
    }
    public var isEmpty: Bool { language == nil && quality == nil && source == nil && streamVersion == nil }
}

extension GrabPreferences {
    /// Les préférences de téléchargement d'un titre : générales, puis ce qu'on a choisi pour lui.
    public func applying(_ mine: MyPreferences, _ choice: TitleChoice?) -> GrabPreferences {
        var p = self
        p.languages = (choice?.language ?? mine.language).releaseOrder
        p.quality = choice?.quality ?? mine.quality
        p.maxSizeGB = mine.maxMovieGB
        p.maxEpisodeGB = mine.maxEpisodeGB
        return p
    }
}

/// Ordre des versions en streaming d'un titre : celle choisie pour ce titre, puis la langue voulue, puis la qualité
/// la plus proche de celle voulue (au-dessus plutôt qu'en dessous).
public enum StreamRank {
    public static func language(of name: String) -> ReleaseLanguage? {
        let l = " " + String(name.lowercased().map { $0.isLetter || $0.isNumber ? $0 : " " }) + " "
        if l.contains(" vostfr ") || l.contains(" vost ") || l.contains(" sub ") || l.contains(" vosfr ") { return .vostfr }
        if l.contains(" multi ") { return .multi }
        if l.contains(" vff ") || l.contains(" truefrench ") { return .vff }
        if l.contains(" vfq ") { return .vfq }
        if l.contains(" vf ") || l.contains(" french ") { return .french }
        return nil
    }

    /// Rang d'une version sans mention de langue mais marquée d'un pays non francophone ; nil sinon.
    static func foreignRank(_ name: String, count: Int) -> Double? {
        guard let c = IPTVCountry.prefixCountry(name) else { return nil }
        if ["FR", "BE", "CH", "LU", "MC", "CA"].contains(c) { return nil }
        return ["EN", "US", "GB", "AU", "IE", "NZ"].contains(c) ? Double(count) : Double(count) + 0.5
    }

    static func target(_ q: QualityChoice) -> ChannelName.Quality {
        switch q {
        case .hd720: .hd
        case .fullHD: .fhd
        case .uhdIfAvailable, .best: .uhd
        }
    }

    public static func order<T>(_ items: [T], name: (T) -> String, label: (T) -> String, language: LanguagePref,
                                quality: QualityChoice, pinned: String? = nil) -> [T] {
        let langs = language.releaseOrder
        let t = target(quality)
        func key(_ i: Int, _ x: T) -> (Int, Double, Int, Int) {
            let n = name(x)
            let pin = pinned != nil && label(x) == pinned ? 0 : 1
            // sans mention, une version française du catalogue : comptée comme VF, après les versions étiquetées
            // une version d'un autre pays (« IT| », « 🇩🇪 ») : en dernier, l'anglais avant les autres langues
            let lr: Double = StreamRank.language(of: n).flatMap { langs.firstIndex(of: $0) }.map(Double.init)
                ?? foreignRank(n, count: langs.count)
                ?? (language == .vf ? 1.5 : Double(langs.count) - 0.5)
            let q = ChannelName.parse(n).quality
            let qs = q == t ? 0 : (q > t ? 1 : 2 + (t.rawValue - q.rawValue))
            return (pin, lr, qs, i)
        }
        return items.enumerated().map { (key($0.offset, $0.element), $0.element) }
            .sorted { $0.0 < $1.0 }
            .map(\.1)
    }
}
