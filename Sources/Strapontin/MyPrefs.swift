import StrapontinCore
import SwiftUI

/// « Mes préférences » (langue, qualité, tailles) et les choix propres à chaque film ou série, qui passent avant.
/// Une seule source pour la fiche, le téléchargement (à la main ou automatique via Ma liste), l'ordre des versions en
/// streaming et les pistes du lecteur.
@MainActor
final class MyPrefs: ObservableObject {
    static let shared = MyPrefs()
    private let d = UserDefaults.standard
    private static let mineKey = "myPreferences", choicesKey = "titleChoices"

    @Published var mine: MyPreferences { didSet { mineChanged(from: oldValue) } }
    @Published private(set) var choices: [String: TitleChoice] = [:]

    private init() {
        if let data = d.data(forKey: Self.mineKey), let m = try? JSONDecoder().decode(MyPreferences.self, from: data) {
            mine = m
        } else {
            mine = MyPreferences()   // réglé juste après par la migration (didSet n'est pas appelé dans init)
        }
        if let data = d.data(forKey: Self.choicesKey), let c = try? JSONDecoder().decode([String: TitleChoice].self, from: data) {
            choices = c
        }
    }

    /// Première ouverture avec « Mes préférences » : on reprend les réglages d'avant, sans rien écraser.
    /// La langue de recherche des téléchargements donne la langue ; qualité et tailles déjà choisies sont gardées ;
    /// les codes audio et sous-titres du lecteur restent tels quels (Réglages › Lecture › Avancé) ; la qualité
    /// propre à chaque série suivie devient son choix.
    func migrateIfNeeded() {
        guard d.data(forKey: Self.mineKey) == nil else { pushToTracker(); return }
        let tracker = TrackerModel.shared
        var m = MyPreferences()
        m.language = LanguagePref.migrated(from: tracker.prefs.languages)
        m.quality = tracker.prefs.quality
        if tracker.prefs.maxSizeGB > 0 { m.maxMovieGB = tracker.prefs.maxSizeGB }
        if tracker.prefs.maxEpisodeGB > 0 { m.maxEpisodeGB = tracker.prefs.maxEpisodeGB }
        for f in tracker.follows {
            if let q = f.quality { choices[f.id, default: TitleChoice()].quality = q }
        }
        saveChoices()
        migrating = true
        mine = m
        migrating = false
    }
    private var migrating = false

    private func mineChanged(from old: MyPreferences) {
        if let data = try? JSONEncoder().encode(mine) { d.set(data, forKey: Self.mineKey) }
        // la langue choisie règle aussi les pistes du lecteur (sauf à la migration : les codes d'avant restent)
        if !migrating, mine.language != old.language {
            AppSettings.shared.audioLangs = mine.language.audioCodes
            AppSettings.shared.subLangs = mine.language.subtitleCodes
        }
        pushToTracker()
    }

    /// Les préférences générales de téléchargement suivent « Mes préférences ».
    private func pushToTracker() {
        let t = TrackerModel.shared
        let p = t.prefs.applying(mine, nil)
        if p != t.prefs { t.prefs = p }
    }

    // MARK: choix par titre (clé « movie:ID » ou « tv:ID » : une série vaut pour tous ses épisodes)

    func choice(_ key: String) -> TitleChoice? { choices[key].flatMap { $0.isEmpty ? nil : $0 } }

    func update(_ key: String, _ change: (inout TitleChoice) -> Void) {
        var c = choices[key] ?? TitleChoice()
        change(&c)
        choices[key] = c.isEmpty ? nil : c
        if key.hasPrefix("tv:") || key.hasPrefix("movie:") { TrackerModel.shared.syncQuality(c.quality, for: key) }
        saveChoices()
    }

    /// « Réinitialiser les choix pour ce titre » : retour aux préférences générales, pistes du lecteur comprises.
    func reset(_ key: String) {
        choices[key] = nil
        TrackerModel.shared.syncQuality(nil, for: key)
        SeriesTracks.clear(key)
        saveChoices()
    }

    private func saveChoices() {
        if let data = try? JSONEncoder().encode(choices) { d.set(data, forKey: Self.choicesKey) }
    }

    func language(_ key: String?) -> LanguagePref { key.flatMap { choice($0)?.language } ?? mine.language }
    func quality(_ key: String?) -> QualityChoice { key.flatMap { choice($0)?.quality } ?? mine.quality }

    /// Préférences de téléchargement pour ce titre.
    func grab(_ key: String) -> GrabPreferences { TrackerModel.shared.prefs.applying(mine, choice(key)) }

    /// Codes audio et sous-titres pour mpv : ceux de la langue choisie pour ce titre, sinon ceux des réglages.
    func trackCodes(_ key: String?) -> (audio: String, subs: String, matching: String) {
        if let l = key.flatMap({ choice($0)?.language }) { return (l.audioCodes, l.subtitleCodes, l.subsWithMatchingAudio) }
        let s = AppSettings.shared
        return (s.audioLangs, s.subLangs, mine.language.subsWithMatchingAudio)
    }

    /// Une ligne discrète pour la fiche : « Pour cette série : VOSTFR · Streaming · 4K si disponible ».
    func summary(_ key: String, kind: MediaKind) -> String? {
        var parts: [String] = []
        let c = choice(key)
        if let l = c?.language { parts.append(l.rawValue) }
        if c?.source == .stream { parts.append("Streaming" + (c?.streamVersion.map { " \($0)" } ?? "")) }
        else if let v = c?.streamVersion { parts.append("version \(v) en streaming") }
        else if c?.source == .file { parts.append("Fichier") }
        if let q = c?.quality { parts.append(q.rawValue) }
        if let t = SeriesTracks.get(key) {
            if let a = t.audio?.language { parts.append("audio \(a)") }
            if let s = t.subtitle?.language { parts.append("sous-titres \(s)") } else if t.subtitle == nil, t.audio != nil { parts.append("sans sous-titres") }
        }
        guard !parts.isEmpty else { return nil }
        return (kind == .tv ? "Pour cette série : " : "Pour ce film : ") + parts.joined(separator: " · ")
    }
}

/// « Pour ce titre » dans le menu ⋯ d'une fiche : langue, qualité, source, et revenir aux préférences.
struct TitleChoiceMenu: View {
    let key: String
    let kind: MediaKind
    @ObservedObject private var prefs = MyPrefs.shared

    var body: some View {
        let c = prefs.choice(key)
        Menu(kind == .tv ? "Pour cette série" : "Pour ce film") {
            Picker("Langue", selection: Binding(get: { c?.language }, set: { v in prefs.update(key) { $0.language = v } })) {
                Text("Comme mes préférences (\(prefs.mine.language.rawValue))").tag(LanguagePref?.none)
                ForEach(LanguagePref.allCases) { Text($0.label).tag(LanguagePref?.some($0)) }
            }
            Picker("Qualité de téléchargement", selection: Binding(get: { c?.quality }, set: { v in prefs.update(key) { $0.quality = v } })) {
                Text("Comme mes préférences (\(prefs.mine.quality.rawValue))").tag(QualityChoice?.none)
                ForEach(QualityChoice.allCases) { Text($0.rawValue).tag(QualityChoice?.some($0)) }
            }
            Picker("Source", selection: Binding(get: { c?.source }, set: { v in prefs.update(key) { $0.source = v; if v != .stream { $0.streamVersion = nil } } })) {
                Text("Le fichier s'il est téléchargé, sinon le streaming").tag(TitleChoice.Source?.none)
                Text("Le streaming d'abord").tag(TitleChoice.Source?.some(.stream))
            }
            Divider()
            Button("Réinitialiser les choix pour ce titre") { prefs.reset(key) }
                .disabled(c == nil && SeriesTracks.get(key) == nil)
        }
    }
}

/// La ligne « Pour cette série : … » sous les boutons d'une fiche.
struct TitleChoiceSummary: View {
    let key: String
    let kind: MediaKind
    @ObservedObject private var prefs = MyPrefs.shared

    var body: some View {
        if let s = prefs.summary(key, kind: kind) {
            HStack(spacing: 8) {
                Label(s, systemImage: "slider.horizontal.3").font(.system(size: 12)).foregroundStyle(.secondary)
                Button("Réinitialiser") { prefs.reset(key) }.buttonStyle(.link).font(.system(size: 12))
                    .help("Revenir à Mes préférences pour ce titre")
            }
        }
    }
}

/// Réglages › Mes préférences.
struct MyPreferencesSection: View {
    @ObservedObject private var prefs = MyPrefs.shared
    @ObservedObject private var tracker = TrackerModel.shared

    var body: some View {
        Section {
            Picker("Langue", selection: $prefs.mine.language) {
                ForEach(LanguagePref.allCases) { Text($0.label).tag($0) }
            }
            Picker("Qualité", selection: $prefs.mine.quality) {
                ForEach(QualityChoice.allCases) { Text($0.rawValue).tag($0) }
            }
            Picker("Taille maximale d'un film", selection: $prefs.mine.maxMovieGB) {
                Text("Sans limite").tag(0.0)
                ForEach([2.0, 4.0, 8.0, 15.0, 30.0], id: \.self) { Text("\(Int($0)) Go").tag($0) }
            }
            Picker("Taille maximale d'un épisode", selection: $prefs.mine.maxEpisodeGB) {
                Text("Sans limite").tag(0.0)
                ForEach([1.0, 2.0, 4.0, 8.0], id: \.self) { Text("\(Int($0)) Go").tag($0) }
            }
        } header: {
            Text("Mes préférences")
        } footer: {
            Text("Valent partout : le bouton Télécharger des fiches, les téléchargements automatiques de Ma liste, l'ordre des versions en streaming, l'audio et les sous-titres du lecteur. En VF, les sous-titres ne s'affichent que si l'audio n'est pas en français. Un titre téléchargé se lit depuis son fichier, sinon en streaming. Ce que tu choisis pour un film ou une série (menu ⋯ de sa fiche, ou dans le lecteur) passe avant.")
                .foregroundStyle(.secondary)
        }
    }
}
